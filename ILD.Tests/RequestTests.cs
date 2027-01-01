using ILD.Tests.Fakes;
using System.Text.Json;
using ILD.Api.Controllers;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Integration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests;

/// <summary>The request (ADR-0048): its life cycle, that only a person decides, who is told, and each kind of ask under Ask and Allow.</summary>
public sealed class RequestTests : IDisposable
{
    private const string Item = "WI-1";

    private readonly TestDb _db = new();
    private readonly RequestStore _store;
    private readonly Mock<IWorkItemNotifier> _notifier = new();
    private readonly Mock<IWorkItemChangeFeed> _feed = new();
    private readonly List<WorkItemChange> _published = [];
    private readonly Mock<IWorkItemManager> _manager = new();
    private readonly Mock<IIssueTracker> _tracker = new();
    private readonly RequestEvents _events;
    private readonly RequestService _service;
    private RequestAsker Asker => new(_service, AgentSessions.Resolver(_db, _manager.Object), _db.LoopRuns);

    public RequestTests()
    {
        _feed.Setup(f => f.PublishAsync(It.IsAny<WorkItemChange>())).Callback<WorkItemChange>(_published.Add).Returns(Task.CompletedTask);
        _store = new RequestStore(_db.Context);
        _events = new RequestEvents(_store, _notifier.Object, _feed.Object);
        _service = new RequestService(
            _store, _events, _manager.Object, _tracker.Object, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns);
    }

    public void Dispose() => _db.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<RequestCreateResult> AskAsync(string kind, string payload, string requesterKind = RequesterKinds.Run, Guid? requester = null, string workItem = Item, string? snapshot = null)
        => _service.CreateAsync(new NewRequest(kind, workItem, $"{kind}:{workItem}", payload, snapshot, requesterKind, requester ?? Guid.NewGuid(), null), Ct);

    private Task<RequestCreateResult> AskOpenPrAsync(Guid run)
        => AskAsync(RequestKinds.OpenPr, new RequestPayloads.OpenPr(run, "b", "main", "t", "d").ToJson(), requester: run);

    private async Task<Guid> SeedGrantAsync(ActorScope scope = ActorScope.Own)
    {
        var permissions = AgentSessions.FullGrant();
        permissions.ManageRuns = ActorPermissionState.Allow;
        permissions.Scope = scope;
        var grant = new ExternalAgentGrant
        {
            Id = Guid.NewGuid(), Name = "ext", TokenHash = Guid.NewGuid().ToString(), CreatedBy = "ada", CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(1), Permissions = permissions,
        };
        _db.Context.ExternalAgentGrants.Add(grant);
        await _db.Context.SaveChangesAsync(Ct);
        return grant.Id;
    }

    private async Task<Request> StoredAsync(Guid id) => (await _store.GetAsync(id, Ct))!;

    // ---- life cycle ----

    [Fact]
    public async Task A_request_is_pending_until_a_person_decides_it_and_the_hub_hears_both()
    {
        var created = (await AskOpenPrAsync(Guid.NewGuid())).Request!;
        Assert.Equal(RequestStates.Pending, created.State);
        _notifier.Verify(n => n.RequestCreatedAsync(created.Id, RequestKinds.OpenPr, Item), Times.Once);

        _manager.Setup(m => m.RejectHumanFeedbackAsync(Item, created.RequesterId, "later", It.IsAny<WorkItemActor?>(), It.IsAny<Guid?>())).ReturnsAsync(true);
        var rejected = await _service.RejectAsync(created.Id, " later ", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, rejected.Outcome);
        Assert.Equal((RequestStates.Rejected, "later", DeciderKinds.Human, "tester"), (rejected.Request!.State, rejected.Request.Reason, rejected.Request.DecidedByKind, rejected.Request.DecidedBy));
        Assert.NotNull(rejected.Request.DecidedAt);
        _notifier.Verify(n => n.RequestDecidedAsync(created.Id, RequestKinds.OpenPr, Item, RequestStates.Rejected), Times.Once);
    }

    [Fact]
    public async Task A_request_about_an_item_of_another_server_is_not_carried_out_and_stays_pending()
    {
        var (one, another) = (Guid.NewGuid(), Guid.NewGuid());
        await _db.Settings.UpsertAsync(LoopRun.ServerIdSetting, one.ToString(), Ct);
        var created = (await AskAsync(RequestKinds.ControlRun, new RequestPayloads.ControlRun(RequestPayloads.ControlRunActions.Queue, null, null, null).ToJson(), RequesterKinds.Chat)).Request!;
        await _db.Settings.UpsertAsync(LoopRun.ServerIdSetting, another.ToString(), Ct);

        var decisions = new[]
        {
            await _service.ApproveAsync(created.Id, TestActors.Human, Ct),
            await _service.RejectAsync(created.Id, null, TestActors.Human, Ct),
            await _service.WithdrawAsync(created.Id, created.RequesterKind, created.RequesterId, Ct),
        };

        Assert.All(decisions, d => Assert.Equal(RequestDecisionOutcome.StillPending, d.Outcome));
        Assert.All(decisions, d => Assert.Contains("another WorkItem Server", d.Error));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(created.Id)).State);
        Assert.Empty(await _store.ListAsync(new RequestQuery(Item), Ct));
        _manager.Verify(m => m.MoveAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<RemoteWorkItemStatus>()), Times.Never);
    }

    [Fact]
    public async Task A_rejection_without_a_reason_keeps_none()
    {
        var created = (await AskOpenPrAsync(Guid.NewGuid())).Request!;

        var rejected = await _service.RejectAsync(created.Id, "   ", TestActors.Human, Ct);

        Assert.Null(rejected.Request!.Reason);
    }

    [Fact]
    public async Task A_newer_request_supersedes_the_requesters_pending_one_and_other_requesters_keep_theirs()
    {
        var run = Guid.NewGuid();
        var first = (await AskOpenPrAsync(run)).Request!;
        var other = (await AskOpenPrAsync(Guid.NewGuid())).Request!;
        var second = (await AskOpenPrAsync(run)).Request!;

        var stored = await StoredAsync(first.Id);
        Assert.Equal(RequestStates.Stale, stored.State);
        Assert.Contains("Superseded", stored.Reason);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(second.Id)).State);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(other.Id)).State);
    }

    [Fact]
    public async Task A_work_item_holds_at_most_twenty_pending_requests()
    {
        for (var i = 0; i < Request.MaxWorkItemRequests; i++)
            Assert.NotNull((await AskAsync(RequestKinds.Merge, "{}")).Request);

        Assert.Null((await AskAsync(RequestKinds.Merge, "{}")).Request);
        Assert.NotNull((await AskAsync(RequestKinds.Merge, "{}", workItem: "WI-2")).Request);
    }

    [Fact]
    public async Task The_ask_to_open_a_pull_request_is_made_however_many_requests_the_work_item_has_waiting()
    {
        for (var i = 0; i < Request.MaxWorkItemRequests; i++)
            Assert.NotNull((await AskAsync(RequestKinds.Merge, "{}")).Request);

        Assert.NotNull((await AskOpenPrAsync(Guid.NewGuid())).Request);
    }

    [Fact]
    public async Task A_requester_holds_at_most_twenty_pending_creates_and_another_requester_still_asks()
    {
        var chat = Guid.NewGuid();
        Task<RequestCreateResult> AskCreateAsync(Guid requester)
            => _service.CreateAsync(new NewRequest(
                RequestKinds.CreateWorkItem, null, RequestTargets.CreateWorkItem(Guid.NewGuid()),
                new RequestPayloads.CreateWorkItem("t", "", Guid.NewGuid(), null, null, null, null, null).ToJson(), null,
                RequesterKinds.Chat, requester, null), Ct);
        for (var i = 0; i < Request.MaxWorkItemRequests; i++)
            Assert.NotNull((await AskCreateAsync(chat)).Request);

        Assert.Null((await AskCreateAsync(chat)).Request);
        Assert.NotNull((await AskCreateAsync(Guid.NewGuid())).Request);
    }

    [Fact]
    public async Task Making_requests_stale_reports_only_those_it_changed_not_one_decided_meanwhile()
    {
        var decided = (await AskAsync(RequestKinds.Merge, "{}")).Request!;
        var waiting = (await AskAsync(RequestKinds.Merge, "{}")).Request!;

        var staled = await _store.StalePendingAsync(RequestKinds.Merge, Item, r =>
        {
            // Approved by a person between the read and the write.
            if (r.Id == decided.Id)
            {
                using var other = _db.Fresh();
                other.Requests.Where(x => x.Id == decided.Id).ExecuteUpdate(s => s.SetProperty(x => x.State, RequestStates.Approved));
            }
            return true;
        }, "moved on", Ct);

        Assert.Equal([waiting.Id], staled.Select(r => r.Id));
        Assert.Equal(RequestStates.Approved, (await StoredAsync(decided.Id)).State);
    }

    [Fact]
    public async Task A_requester_withdraws_its_own_pending_request_and_nobody_elses()
    {
        var created = (await AskAsync(RequestKinds.Merge, "{}", RequesterKinds.Run, Guid.NewGuid())).Request!;

        var refused = await _service.WithdrawAsync(created.Id, RequesterKinds.Chat, created.RequesterId, Ct);
        var withdrawn = await _service.WithdrawAsync(created.Id, RequesterKinds.Run, created.RequesterId, Ct);

        Assert.Equal(RequestDecisionOutcome.NotPending, refused.Outcome);
        Assert.Equal(RequestDecisionOutcome.Withdrawn, withdrawn.Outcome);
        Assert.Equal(RequestDecisionOutcome.NotPending, (await _service.ApproveAsync(created.Id, TestActors.Human, Ct)).Outcome);
    }

    // ---- only a person decides ----

    [Theory]
    [InlineData(RemoteWorkItemActorKind.Agent)]
    [InlineData(RemoteWorkItemActorKind.System)]
    public async Task Only_a_person_decides_a_request(RemoteWorkItemActorKind kind)
    {
        var created = (await AskOpenPrAsync(Guid.NewGuid())).Request!;
        var notPerson = new WorkItemActor("instance-user", kind, "someone");

        var approved = await _service.ApproveAsync(created.Id, notPerson, Ct);
        var rejected = await _service.RejectAsync(created.Id, null, notPerson, Ct);

        Assert.Equal(RequestDecisionOutcome.NotHuman, approved.Outcome);
        Assert.Equal(RequestDecisionOutcome.NotHuman, rejected.Outcome);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(created.Id)).State);
        _manager.Verify(m => m.SubmitHumanFeedbackInputAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<WorkItemActor?>(), It.IsAny<Guid?>()), Times.Never);
    }

    // ---- the asker is told ----

    [Fact]
    public async Task A_decision_is_published_with_the_chat_that_asked_so_the_chat_can_be_woken()
    {
        var chat = Guid.NewGuid();
        _tracker.Setup(t => t.CommentAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteIssueCommentResult(true, "https://example.test/c/1", null));
        _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView { Id = Item, IssueUrl = "https://example.test/i/1" });
        var created = (await AskAsync(RequestKinds.IssueComment, new RequestPayloads.IssueComment("https://example.test/i/1", "hi").ToJson(), RequesterKinds.Chat, chat)).Request!;

        await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        var change = Assert.Single(_published);
        Assert.Equal((WorkItemChangeKind.RequestDecided, created.Id, RequestStates.Approved, chat, "https://example.test/c/1"),
            (change.Kind, change.RequestId, change.RequestState, change.RequestChatSessionId, change.RequestOutcome));
    }

    [Fact]
    public async Task A_grants_read_route_shows_only_its_own_requests_and_how_they_came_out()
    {
        var grant = await SeedGrantAsync();
        var mine = (await AskAsync(RequestKinds.Merge, new RequestPayloads.Merge("https://example.test/pr/1", "abc", true).ToJson(), RequesterKinds.Grant, grant)).Request!;
        await AskAsync(RequestKinds.Merge, new RequestPayloads.Merge("https://example.test/pr/2", "abc", true).ToJson(), RequesterKinds.Grant, Guid.NewGuid(), workItem: "WI-2");
        await _service.RejectAsync(mine.Id, "not yet", TestActors.Human, Ct);

        var controller = AgentAs(AgentTokenSource.Grant, grant);
        var listed = Json(Assert.IsType<OkObjectResult>(await controller.Requests.ListOwnRequests(_store, cancellationToken: Ct)).Value);
        var read = Assert.IsType<OkObjectResult>(await controller.Requests.GetOwnRequest(mine.Id, _store, Ct));
        var someoneElses = await AgentAs(AgentTokenSource.Grant, await SeedGrantAsync()).Requests.GetOwnRequest(mine.Id, _store, Ct);

        var row = Assert.Single(listed.EnumerateArray());
        Assert.Equal(("rejected", "not yet"), (row.GetProperty("state").GetString(), row.GetProperty("reason").GetString()));
        Assert.Equal("rejected", Json(read.Value).GetProperty("state").GetString());
        Assert.IsType<NotFoundResult>(someoneElses);
    }

    [Fact]
    public async Task A_grants_wait_sees_its_request_decided_and_not_anothers()
    {
        var grant = Guid.NewGuid();
        var created = (await AskAsync(RequestKinds.Merge, "{}", RequesterKinds.Grant, grant)).Request!;
        var server = new Mock<IWorkItemServerClient>();
        server.Setup(s => s.GetAsync(It.IsAny<WorkItemServerOptions>(), Item, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteWorkItem { Id = Item, Status = RemoteWorkItemStatus.Running });
        var watcher = new ILD.Api.Services.WorkItemChangeWatcher(server.Object, _db.ServerOptions, _db.Context, new WorkItemChangeFeed());
        var first = await watcher.WaitAsync([Item], grant, null, TimeSpan.Zero, Ct);
        var other = Guid.NewGuid();
        var othersFirst = await watcher.WaitAsync([Item], other, null, TimeSpan.Zero, Ct);

        await _store.RejectAsync(created.Id, null, "tester", Ct);

        var mine = await watcher.WaitAsync([Item], grant, first.Cursor, TimeSpan.Zero, Ct);
        var someoneElse = await watcher.WaitAsync([Item], other, othersFirst.Cursor, TimeSpan.Zero, Ct);
        Assert.Single(mine.Changed);
        Assert.Empty(someoneElse.Changed);
    }

    // ---- open PR ----

    private sealed record ParkedAsk(Guid Run, Guid Visit, Request Asked);

    private async Task<ParkedAsk> ParkedOnTheAskAsync(bool recordVisit = true)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var node = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, NodeType = NodeType.PR, Label = "Open PR" };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = Item, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.WaitingHuman, CurrentNodeId = node.Id,
            HumanFeedbackReason = HumanFeedbackReasons.OpenPrAwaitingApproval, RecoveryPolicy = RecoveryPolicy.AutoResume,
        };
        var visit = new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = run.Id, LoopNodeId = node.Id, Status = LoopRunNodeStatus.WaitingHuman, StartedAt = DateTime.UtcNow };
        var fix = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = version.Id, NodeType = NodeType.Human, Label = "Fix" };
        _db.Context.AddRange(template, version, node, fix, run, visit,
            new LoopNodeEdge { Id = Guid.NewGuid(), SourceNodeId = node.Id, TargetNodeId = fix.Id, EdgeType = EdgeType.Custom, Name = LoopOutputs.OnRejected });
        await _db.Context.SaveChangesAsync(Ct);
        var asked = (await _service.CreateAsync(new NewRequest(
            RequestKinds.OpenPr, Item, $"{RequestKinds.OpenPr}:{Item}", new RequestPayloads.OpenPr(run.Id, "b", "main", "t", "d").ToJson(), null,
            RequesterKinds.Run, run.Id, null, RunNodeId: recordVisit ? visit.Id : null), Ct)).Request!;
        return new ParkedAsk(run.Id, visit.Id, asked);
    }

    [Fact]
    public async Task Approving_an_open_pr_request_continues_the_run_at_the_visit_it_asked_at_under_the_persons_name()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, TestActors.Human, true)).ReturnsAsync(true);

        var decision = await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, TestActors.Human, true), Times.Once);
    }

    [Fact]
    public async Task An_edited_approval_keeps_what_was_asked_and_what_was_approved_and_the_run_gets_the_approved_text()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, TestActors.Human, true)).ReturnsAsync(true);

        var decision = await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, new OpenPrEdit("  Better title ", "## Better body"), Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        var stored = await StoredAsync(parked.Asked.Id);
        Assert.Equal("t", RequestPayloads.OpenPr.Read(stored.Payload).Title);
        Assert.Equal(("Better title", "## Better body"), (RequestPayloads.OpenPr.Read(stored.ApprovedPayload!).Title, RequestPayloads.OpenPr.Read(stored.ApprovedPayload!).Body));
        var approved = await _service.ApprovedOpenPrAsync(Item, parked.Run, await PrNodeOfAsync(parked), Ct);
        Assert.Equal(("b", "main", "Better title", "## Better body"), (approved!.Branch, approved.Target, approved.Title, approved.Body));
    }

    [Theory]
    [InlineData("t", "d", "t", "d", false)]
    [InlineData("New", null, "New", "d", true)]
    [InlineData(null, "Other", "t", "Other", true)]
    public async Task An_edit_keeps_what_it_leaves_out_and_records_only_what_differs(
        string? title, string? description, string approvedTitle, string approvedBody, bool recorded)
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, TestActors.Human, true)).ReturnsAsync(true);

        await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, new OpenPrEdit(title, description), Ct);

        Assert.Equal(recorded, (await StoredAsync(parked.Asked.Id)).ApprovedPayload is not null);
        Assert.Equal((approvedTitle, approvedBody), await ApprovedTextAsync(parked));
    }

    private async Task<Guid> PrNodeOfAsync(ParkedAsk parked)
        => (await _db.Context.LoopRunNodes.SingleAsync(v => v.Id == parked.Visit, Ct)).LoopNodeId;

    private async Task<(string, string)> ApprovedTextAsync(ParkedAsk parked)
        => await _service.ApprovedOpenPrAsync(Item, parked.Run, await PrNodeOfAsync(parked), Ct) is { } approved
            ? (approved.Title, approved.Body)
            : default;

    [Theory]
    [InlineData("", null)]
    [InlineData(" \t", "body")]
    [InlineData(null, "too long")]
    public async Task An_unusable_edit_is_refused_and_leaves_the_request_pending(string? title, string? description)
    {
        var parked = await ParkedOnTheAskAsync();
        var edit = description == "too long"
            ? new OpenPrEdit(title, new string('x', RequestPayloads.OpenPr.MaxBodyLength + 1))
            : new OpenPrEdit(title, description);

        var decision = await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, edit, Ct);

        Assert.Equal(RequestDecisionOutcome.Invalid, decision.Outcome);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WorkItemActor?>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task A_title_too_long_for_a_pull_request_is_refused()
    {
        var parked = await ParkedOnTheAskAsync();

        var decision = await _service.ApproveAsync(parked.Asked.Id, TestActors.Human,
            new OpenPrEdit(new string('x', RequestPayloads.OpenPr.MaxTitleLength + 1), null), Ct);

        Assert.Equal(RequestDecisionOutcome.Invalid, decision.Outcome);
    }

    [Fact]
    public async Task A_title_and_description_are_refused_for_any_other_kind_of_request()
    {
        var created = (await AskAsync(RequestKinds.IssueComment, new RequestPayloads.IssueComment("https://example.com/o/r/issues/1", "hi").ToJson())).Request!;

        var decision = await _service.ApproveAsync(created.Id, TestActors.Human, new OpenPrEdit("Title", null), Ct);

        Assert.Equal(RequestDecisionOutcome.Invalid, decision.Outcome);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(created.Id)).State);
        _tracker.Verify(t => t.CommentAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task An_edited_approval_that_could_not_be_delivered_drops_the_edit_with_the_claim()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new HttpRequestException("down"));

        var decision = await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, new OpenPrEdit("Other", null), Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Null((await StoredAsync(parked.Asked.Id)).ApprovedPayload);
        Assert.Null(await _service.ApprovedOpenPrAsync(Item, parked.Run, await PrNodeOfAsync(parked), Ct));
    }

    [Fact]
    public async Task An_approval_no_longer_holds_once_another_node_of_the_run_started_after_it_or_for_another_pr_node()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, TestActors.Human, true)).ReturnsAsync(true);
        await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, Ct);
        var prNode = await PrNodeOfAsync(parked);

        Assert.NotNull(await _service.ApprovedOpenPrAsync(Item, parked.Run, prNode, Ct));
        Assert.Null(await _service.ApprovedOpenPrAsync(Item, parked.Run, Guid.NewGuid(), Ct));

        await MoveToAHumanNodeAsync(parked.Run);

        Assert.Null(await _service.ApprovedOpenPrAsync(Item, parked.Run, prNode, Ct));
    }

    [Fact]
    public async Task Rejecting_an_open_pr_request_sends_the_run_down_on_rejected_with_the_reason_from_the_visit_it_asked_at()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "wrong branch", TestActors.Human, true)).ReturnsAsync(true);

        var decision = await _service.RejectAsync(parked.Asked.Id, "wrong branch", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "wrong branch", TestActors.Human, true), Times.Once);
    }

    private static readonly WorkItemActor Chat = WorkItemActor.ChatControl("tester", "Follow 806", Guid.NewGuid());

    [Fact]
    public async Task A_chat_rejecting_an_open_pr_request_is_recorded_as_the_chat_and_sends_the_run_back_with_its_text()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "fix the test", Chat, true)).ReturnsAsync(true);

        var decision = await _service.RejectAsync(parked.Asked.Id, "fix the test", Chat, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        var stored = await StoredAsync(parked.Asked.Id);
        Assert.Equal((RequestStates.Rejected, DeciderKinds.Chat, "Follow 806 (chat)", "fix the test"), (stored.State, stored.DecidedByKind, stored.DecidedBy, stored.Reason));
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "fix the test", Chat, true), Times.Once);
    }

    [Fact]
    public async Task A_chat_approving_an_open_pr_request_is_recorded_as_the_chat_and_continues_the_run()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, Chat, true)).ReturnsAsync(true);

        var decision = await _service.ApproveAsync(parked.Asked.Id, Chat, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        var stored = await StoredAsync(parked.Asked.Id);
        Assert.Equal((DeciderKinds.Chat, "Follow 806 (chat)"), (stored.DecidedByKind, stored.DecidedBy));
    }

    [Fact]
    public async Task A_grant_deciding_an_open_pr_request_is_recorded_by_its_name_without_its_id()
    {
        var parked = await ParkedOnTheAskAsync();
        var grant = WorkItemActor.External("tester", "release grant", Guid.NewGuid());
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "fix the test", grant, true)).ReturnsAsync(true);

        await _service.RejectAsync(parked.Asked.Id, "fix the test", grant, Ct);

        var stored = await StoredAsync(parked.Asked.Id);
        Assert.Equal((DeciderKinds.ExternalAgent, "release grant (grant)"), (stored.DecidedByKind, stored.DecidedBy));
    }

    [Fact]
    public async Task A_chat_does_not_decide_any_other_kind_of_request()
    {
        var created = (await AskAsync(RequestKinds.Merge, "{}")).Request!;

        Assert.Equal(RequestDecisionOutcome.NotHuman, (await _service.ApproveAsync(created.Id, Chat, Ct)).Outcome);
        Assert.Equal(RequestDecisionOutcome.NotHuman, (await _service.RejectAsync(created.Id, null, Chat, Ct)).Outcome);
    }

    private async Task<Request> SendBackRequestAsync(ParkedAsk parked)
        => (await AskAsync(RequestKinds.AnswerRun,
            new RequestPayloads.AnswerRun(parked.Run, parked.Visit, "OnFailure", "fix the test", "found a problem").ToJson(),
            RequesterKinds.Chat, Guid.NewGuid())).Request!;

    [Fact]
    public async Task Approving_a_send_back_request_rejects_the_open_pr_request_and_sends_the_run_back_as_the_person()
    {
        var parked = await ParkedOnTheAskAsync();
        var sendBack = await SendBackRequestAsync(parked);
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "fix the test", TestActors.Human, true)).ReturnsAsync(true);

        var decision = await _service.ApproveAsync(sendBack.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        var openPr = await StoredAsync(parked.Asked.Id);
        Assert.Equal((RequestStates.Rejected, "tester", "fix the test"), (openPr.State, openPr.DecidedBy, openPr.Reason));
    }

    [Fact]
    public async Task Rejecting_a_send_back_request_leaves_the_open_pr_ask_pending()
    {
        var parked = await ParkedOnTheAskAsync();
        var sendBack = await SendBackRequestAsync(parked);

        await _service.RejectAsync(sendBack.Id, null, TestActors.Human, Ct);

        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
        Assert.Equal(await PendingAsync(parked), parked.Asked.Id);
    }

    [Fact]
    public async Task Approving_a_send_back_while_the_open_pr_request_is_being_approved_sends_nothing_and_stays_pending()
    {
        var parked = await ParkedOnTheAskAsync();
        var sendBack = await SendBackRequestAsync(parked);
        await _store.ClaimApprovalAsync(parked.Asked.Id, "ada", null, Ct);

        var decision = await _service.ApproveAsync(sendBack.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(sendBack.Id)).State);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(
            It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WorkItemActor?>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task A_send_back_when_the_work_item_server_is_unreachable_leaves_both_requests_pending()
    {
        var parked = await ParkedOnTheAskAsync();
        var sendBack = await SendBackRequestAsync(parked);
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "fix the test", TestActors.Human, true))
            .ThrowsAsync(new HttpRequestException("down"));

        var decision = await _service.ApproveAsync(sendBack.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(sendBack.Id)).State);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
    }

    [Fact]
    public async Task Approving_a_send_back_after_on_rejected_became_unwired_goes_stale_and_leaves_the_open_pr_request_pending()
    {
        var parked = await ParkedOnTheAskAsync();
        var sendBack = await SendBackRequestAsync(parked);
        _db.Context.LoopNodeEdges.RemoveRange(_db.Context.LoopNodeEdges.Where(e => e.Name == LoopOutputs.OnRejected));
        await _db.Context.SaveChangesAsync(Ct);

        var decision = await _service.ApproveAsync(sendBack.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Contains("has no 'OnFailure' connection", (await StoredAsync(sendBack.Id)).FailureMessage);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(
            It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WorkItemActor?>(), It.IsAny<bool>()), Times.Never);
    }

    private async Task<Guid?> PendingAsync(ParkedAsk parked) => (await _service.PendingOpenPrAsync(Item, parked.Run, null, Ct))?.Id;

    [Fact]
    public async Task Approving_an_open_pr_request_whose_run_moved_on_makes_it_stale_with_the_reason()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new HumanFeedbackRefusedException("The question this answer is for is no longer open."));

        var decision = await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Equal(("The question this answer is for is no longer open.", RequestStates.Stale), (decision.Request!.FailureMessage, decision.Request.State));
    }

    [Fact]
    public async Task An_old_open_pr_request_never_answers_the_human_node_the_run_is_parked_on_now()
    {
        var parked = await ParkedOnTheAskAsync();
        await MoveToAHumanNodeAsync(parked.Run);
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new HumanFeedbackRefusedException("The question this answer is for is no longer open."));

        var found = await _service.PendingOpenPrAsync(Item, parked.Run, null, Ct);
        var decision = await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, Ct);

        Assert.Null(found);
        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        _manager.Verify(m => m.SubmitHumanFeedbackInputAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<WorkItemActor?>(), It.IsAny<Guid?>()), Times.Never);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.Is<Guid>(v => v != parked.Visit), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WorkItemActor?>(), It.IsAny<bool>()), Times.Never);
    }

    private async Task MoveToAHumanNodeAsync(Guid runId)
    {
        var run = await _db.Context.LoopRuns.SingleAsync(r => r.Id == runId, Ct);
        var human = new LoopNode { Id = Guid.NewGuid(), LoopTemplateVersionId = run.LoopTemplateVersionId, NodeType = NodeType.Human, Label = "Ask" };
        _db.Context.LoopNodes.Add(human);
        _db.Context.LoopRunNodes.Add(new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = runId, LoopNodeId = human.Id, Status = LoopRunNodeStatus.WaitingHuman, StartedAt = DateTime.UtcNow.AddMinutes(1) });
        foreach (var earlier in await _db.Context.LoopRunNodes.Where(n => n.LoopRunId == runId).ToListAsync(Ct))
            earlier.Status = LoopRunNodeStatus.Interrupted;
        run.CurrentNodeId = human.Id;
        run.HumanFeedbackReason = null;
        await _db.Context.SaveChangesAsync(Ct);
    }

    [Fact]
    public async Task The_ask_a_run_is_parked_on_is_the_one_the_action_tab_decides()
    {
        var parked = await ParkedOnTheAskAsync();

        Assert.Equal(parked.Asked.Id, (await _service.PendingOpenPrAsync(Item, parked.Run, null, Ct))!.Id);
        Assert.Null(await _service.PendingOpenPrAsync(Item, Guid.NewGuid(), null, Ct));
    }

    [Fact]
    public async Task An_open_pr_request_cannot_be_withdrawn_by_its_run()
    {
        var parked = await ParkedOnTheAskAsync();

        var refused = await _service.WithdrawAsync(parked.Asked.Id, RequesterKinds.Run, parked.Run, Ct);

        Assert.Equal(RequestDecisionOutcome.CannotWithdraw, refused.Outcome);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
    }

    [Fact]
    public async Task An_outage_on_approving_an_open_pr_request_leaves_it_pending_and_reports_the_error()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new HttpRequestException("down"));

        var decision = await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains("cannot be reached", decision.Error);
        var stored = await StoredAsync(parked.Asked.Id);
        Assert.Equal((RequestStates.Pending, null), (stored.State, stored.DecidedBy));
    }

    [Fact]
    public async Task An_outage_on_rejecting_an_open_pr_request_puts_it_back_to_pending_and_says_so_to_the_hub()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "no", It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new HttpRequestException("down"));

        var decision = await _service.RejectAsync(parked.Asked.Id, "no", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains("cannot be reached", decision.Error);
        var stored = await StoredAsync(parked.Asked.Id);
        Assert.Equal((RequestStates.Pending, null, null), (stored.State, stored.DecidedBy, stored.DecidedAt));
        Assert.Contains("cannot be reached", stored.Reason);
        _notifier.Verify(n => n.RequestDecidedAsync(parked.Asked.Id, RequestKinds.OpenPr, Item, RequestStates.Pending), Times.Once);
    }

    [Fact]
    public async Task A_timeout_on_approving_an_open_pr_request_is_an_outage_and_leaves_it_pending()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, TestActors.Human, true))
            .ThrowsAsync(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        var decision = await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains("cannot be reached", decision.Error);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
    }

    [Fact]
    public async Task A_timeout_on_rejecting_an_open_pr_request_puts_it_back_to_pending_even_when_the_caller_has_gone_away()
    {
        var parked = await ParkedOnTheAskAsync();
        using var gone = new CancellationTokenSource();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "no", It.IsAny<WorkItemActor?>(), true))
            .Returns(() => { gone.Cancel(); throw new TaskCanceledException("timeout"); });

        var decision = await _service.RejectAsync(parked.Asked.Id, "no", TestActors.Human, gone.Token);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
    }

    [Fact]
    public async Task Rejecting_an_open_pr_request_made_with_no_visit_answers_the_ask_the_run_is_parked_on()
    {
        var parked = await ParkedOnTheAskAsync(recordVisit: false);
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "later", TestActors.Human, true)).ReturnsAsync(true);

        var decision = await _service.RejectAsync(parked.Asked.Id, "later", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "later", TestActors.Human, true), Times.Once);
    }

    [Fact]
    public async Task Rejecting_a_leftover_open_pr_request_sends_nothing_to_a_run_parked_on_the_merge_wait()
    {
        var parked = await ParkedOnTheAskAsync(recordVisit: false);
        var run = await _db.Context.LoopRuns.SingleAsync(r => r.Id == parked.Run, Ct);
        run.HumanFeedbackReason = HumanFeedbackReasons.PrAwaitingMerge;
        await _db.Context.SaveChangesAsync(Ct);

        var decision = await _service.RejectAsync(parked.Asked.Id, "later", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        Assert.Equal(RequestStates.Rejected, (await StoredAsync(parked.Asked.Id)).State);
        _manager.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Rejecting_a_leftover_open_pr_request_sends_nothing_to_a_run_parked_on_a_later_human_node()
    {
        var parked = await ParkedOnTheAskAsync(recordVisit: false);
        await MoveToAHumanNodeAsync(parked.Run);

        var decision = await _service.RejectAsync(parked.Asked.Id, "later", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        _manager.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task The_Action_tab_answer_on_the_open_pr_ask_settles_a_request_that_has_no_visit_id()
    {
        var parked = await ParkedOnTheAskAsync(recordVisit: false);
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, It.IsAny<WorkItemActor?>(), true)).ReturnsAsync(true);

        Assert.Equal(parked.Asked.Id, (await _service.PendingOpenPrAsync(Item, parked.Run, null, Ct))!.Id);
        Assert.IsType<OkResult>(await ActionTab().HumanFeedbackInput(Item, new HumanFeedbackInputRequest { RunId = parked.Run, Input = "" }));

        Assert.Equal(RequestStates.Approved, (await StoredAsync(parked.Asked.Id)).State);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, It.IsAny<WorkItemActor?>(), true), Times.Once);
    }

    [Fact]
    public async Task A_leftover_open_pr_request_is_not_found_once_the_run_waits_somewhere_else()
    {
        var parked = await ParkedOnTheAskAsync(recordVisit: false);
        await MoveToAHumanNodeAsync(parked.Run);

        Assert.Null(await _service.PendingOpenPrAsync(Item, parked.Run, null, Ct));
    }

    public static TheoryData<string> KindsThatTimeOut() => new()
    {
        RequestKinds.Merge, RequestKinds.AnswerRun, RequestKinds.WorkItemEdit, RequestKinds.CreateWorkItem, RequestKinds.ControlRun, RequestKinds.IssueComment,
    };

    [Theory]
    [MemberData(nameof(KindsThatTimeOut))]
    public async Task A_timeout_on_approving_any_kind_is_an_outage_and_leaves_the_request_pending(string kind)
    {
        var timeout = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout");
        var run = Guid.NewGuid();
        string payload;
        string? snapshot = null;
        switch (kind)
        {
            case RequestKinds.Merge:
                payload = new RequestPayloads.Merge("https://example.test/pr/1", null, false).ToJson();
                _manager.Setup(m => m.MergePullRequestAsync(It.IsAny<WorkItemActor>(), Item, false, It.IsAny<string?>())).ThrowsAsync(timeout);
                break;
            case RequestKinds.AnswerRun:
                payload = new RequestPayloads.AnswerRun(run, Guid.NewGuid(), "OnSuccess", "yes", "r").ToJson();
                _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, run, It.IsAny<Guid>(), "OnSuccess", "yes", It.IsAny<WorkItemActor?>())).ThrowsAsync(timeout);
                break;
            case RequestKinds.WorkItemEdit:
                payload = new RequestPayloads.WorkItemEdit("T", null, null, null, null, null, null, null, null).ToJson();
                snapshot = new RequestPayloads.WorkItemEditSnapshot("Old", null, [], null, null, null, null).ToJson();
                _manager.Setup(m => m.ApplyEditAsync(It.IsAny<WorkItemActor>(), Item, It.IsAny<RequestPayloads.WorkItemEdit>(), It.IsAny<RequestPayloads.WorkItemEditSnapshot>())).ThrowsAsync(timeout);
                break;
            case RequestKinds.CreateWorkItem:
                payload = new RequestPayloads.CreateWorkItem("Fix it", "Details", Guid.NewGuid(), null, null, null, null, null).ToJson();
                _manager.Setup(m => m.CreateWorkItemAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<IEnumerable<string>?>(),
                    It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<RemoteWorkItemPermissions?>(), It.IsAny<string?>())).ThrowsAsync(timeout);
                break;
            case RequestKinds.IssueComment:
                payload = new RequestPayloads.IssueComment("https://example.test/i/1", "hi").ToJson();
                _manager.Setup(m => m.GetWorkItemAsync(Item)).ThrowsAsync(timeout);
                break;
            default:
                payload = new RequestPayloads.ControlRun(RequestPayloads.ControlRunActions.Queue, null, null, null).ToJson();
                _manager.Setup(m => m.MoveAsync(It.IsAny<WorkItemActor>(), Item, RemoteWorkItemStatus.WorkQueue)).ThrowsAsync(timeout);
                break;
        }
        var created = (await AskAsync(kind, payload, RequesterKinds.Chat, snapshot: snapshot)).Request!;

        var decision = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains("cannot be reached", decision.Error);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(created.Id)).State);
    }

    [Fact]
    public async Task A_rejection_of_an_open_pr_request_whose_run_moved_on_stays_rejected()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnFailure", "no", It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new HumanFeedbackRefusedException("The question this answer is for is no longer open."));

        var decision = await _service.RejectAsync(parked.Asked.Id, "no", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
    }

    [Fact]
    public async Task An_open_pr_request_goes_stale_when_its_run_ends_and_not_when_another_one_does()
    {
        var run = Guid.NewGuid();
        var created = (await AskOpenPrAsync(run)).Request!;
        var runs = new Mock<ILoopRunStore>();
        runs.Setup(r => r.GetByIdAsync(run)).ReturnsAsync(new LoopRun { Id = run, WorkItemId = Item, PrUrl = "https://example.test/pr/1" });
        var services = new ServiceCollection().AddSingleton<IRequestEvents>(_events).AddSingleton<ILoopRunStore>(runs.Object).BuildServiceProvider();
        var feed = new WorkItemChangeFeed();
        var recorder = new RequestChangeRecorder(feed, services.GetRequiredService<IServiceScopeFactory>());
        await recorder.StartAsync(Ct);

        await feed.PublishAsync(new WorkItemChange(Item, Guid.NewGuid(), WorkItemChangeKind.Completed));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(created.Id)).State);
        await feed.PublishAsync(new WorkItemChange(Item, run, WorkItemChangeKind.Failed, "boom"));

        Assert.Equal(RequestStates.Stale, (await StoredAsync(created.Id)).State);
    }

    private WorkItemsController ActionTab()
        => TestActors.SignedIn(new WorkItemsController(
            _manager.Object, new Mock<ILoopEngine>().Object, new Mock<IWorkItemPreview>().Object, new Mock<IRepositoryManager>().Object,
            _db.LoopRuns, _db.Providers, new Mock<IBranchNameOverrideService>().Object,
            ILD.Core.Services.Attachments.AttachmentLimits.FromEnvironment(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WorkItemsController>.Instance, _service));

    [Fact]
    public async Task The_Action_tab_answer_on_an_open_pr_park_decides_its_request_and_any_other_answer_goes_to_the_run()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", string.Empty, It.IsAny<WorkItemActor?>(), true)).ReturnsAsync(true);
        _manager.Setup(m => m.RejectHumanFeedbackAsync(Item, It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<WorkItemActor?>(), It.IsAny<Guid?>())).ReturnsAsync(true);
        var controller = ActionTab();

        Assert.IsType<OkResult>(await controller.HumanFeedbackInput(Item, new HumanFeedbackInputRequest { RunId = parked.Run, Input = "" }));

        Assert.Equal((RequestStates.Approved, "tester"), ((await StoredAsync(parked.Asked.Id)).State, (await StoredAsync(parked.Asked.Id)).DecidedBy));
        var other = Guid.NewGuid();
        Assert.IsType<OkResult>(await controller.HumanFeedbackReject(Item, new HumanFeedbackRejectRequest { RunId = other, Input = "no" }));
        _manager.Verify(m => m.RejectHumanFeedbackAsync(Item, other, "no", null, It.IsAny<Guid?>()), Times.Once);
    }

    [Fact]
    public async Task An_answer_naming_an_earlier_visit_of_the_open_pr_park_is_a_409_and_leaves_its_request_pending()
    {
        var parked = await ParkedOnTheAskAsync();
        var old = Guid.NewGuid();
        _manager.Setup(m => m.SubmitHumanFeedbackInputAsync(Item, parked.Run, string.Empty, null, old))
            .ThrowsAsync(new HumanFeedbackRefusedException("The question this answer is for is no longer open."));

        var result = await ActionTab().HumanFeedbackInput(Item, new HumanFeedbackInputRequest { RunId = parked.Run, RunNodeId = old, Input = "" });

        Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
    }

    [Fact]
    public async Task The_Action_tab_approve_of_the_open_pr_ask_hands_the_run_what_was_typed()
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", "use a squash", It.IsAny<WorkItemActor?>(), true)).ReturnsAsync(true);

        Assert.IsType<OkResult>(await ActionTab().HumanFeedbackInput(Item, new HumanFeedbackInputRequest { RunId = parked.Run, Input = "use a squash" }));

        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, "OnSuccess", "use a squash", It.IsAny<WorkItemActor?>(), true), Times.Once);
    }

    [Fact]
    public async Task The_Action_tab_answers_the_node_the_run_is_parked_on_with_what_was_typed_and_leaves_an_old_open_pr_request_alone()
    {
        var parked = await ParkedOnTheAskAsync();
        await MoveToAHumanNodeAsync(parked.Run);
        _manager.Setup(m => m.SubmitHumanFeedbackInputAsync(Item, parked.Run, "use the blue one", It.IsAny<WorkItemActor?>(), It.IsAny<Guid?>())).ReturnsAsync(true);

        Assert.IsType<OkResult>(await ActionTab().HumanFeedbackInput(Item, new HumanFeedbackInputRequest { RunId = parked.Run, Input = "use the blue one" }));

        _manager.Verify(m => m.SubmitHumanFeedbackInputAsync(Item, parked.Run, "use the blue one", It.IsAny<WorkItemActor?>(), It.IsAny<Guid?>()), Times.Once);
        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WorkItemActor?>(), It.IsAny<bool>()), Times.Never);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
    }

    // ---- what is written, and who decided it ----

    [Fact]
    public async Task A_failure_message_longer_than_its_column_is_cut_so_the_request_does_not_stay_approved()
    {
        _tracker.Setup(t => t.CommentAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteIssueCommentResult(false, null, new string('x', 5000)));
        _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView { Id = Item, IssueUrl = "https://example.test/i/1" });
        var created = (await AskAsync(RequestKinds.IssueComment, new RequestPayloads.IssueComment("https://example.test/i/1", "hi").ToJson(), RequesterKinds.Chat)).Request!;

        await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        var stored = await StoredAsync(created.Id);
        Assert.Equal(RequestStates.Stale, stored.State);
        Assert.Equal(Request.MaxFailureLength, stored.FailureMessage!.Length);
    }

    [Fact]
    public async Task A_rejection_reason_and_an_outcome_longer_than_their_columns_are_cut()
    {
        var rejected = (await AskAsync(RequestKinds.IssueComment, "{}", RequesterKinds.Chat)).Request!;
        var approved = (await AskAsync(RequestKinds.IssueComment, "{}", RequesterKinds.Chat, workItem: "WI-2")).Request!;
        await _service.RejectAsync(rejected.Id, new string('r', 5000), TestActors.Human, Ct);
        await _store.ClaimApprovalAsync(approved.Id, "tester", null, Ct);
        await _store.RecordOutcomeAsync(approved.Id, new string('o', 5000), Ct);

        Assert.Equal(Request.MaxReasonLength, (await StoredAsync(rejected.Id)).Reason!.Length);
        Assert.Equal(Request.MaxOutcomeLength, (await StoredAsync(approved.Id)).Outcome!.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_whole_reason_for_not_opening_a_pull_request_is_delivered_and_the_request_keeps_a_marked_copy(bool decidedByChat)
    {
        var run = Guid.NewGuid();
        var visit = Guid.NewGuid();
        var asked = (await _service.CreateAsync(new NewRequest(
            RequestKinds.OpenPr, Item, $"{RequestKinds.OpenPr}:{Item}", new RequestPayloads.OpenPr(run, "b", "main", "t", "d").ToJson(), null,
            RequesterKinds.Run, run, null, RunNodeId: visit), Ct)).Request!;
        // The emoji straddles the place where the stored copy is cut.
        var reason = new string('r', Request.MaxReasonLength - 2) + "\U0001F600" + new string('s', 3000);

        await _service.RejectAsync(asked.Id, $" {reason}\0 ", decidedByChat ? WorkItemActor.Chat("alice", Guid.NewGuid()) : TestActors.Human, Ct);

        _manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(
            Item, run, visit, nameof(EdgeType.OnFailure), reason, It.IsAny<WorkItemActor?>(), true), Times.Once);
        Assert.Equal(new string('r', Request.MaxReasonLength - 2) + "…", (await StoredAsync(asked.Id)).Reason);
    }

    [Fact]
    public async Task A_request_given_back_as_stale_because_the_requester_asked_again_keeps_no_decider()
    {
        var first = (await AskAsync(RequestKinds.Merge, "{}", RequesterKinds.Chat, Guid.Parse("11111111-1111-1111-1111-111111111111"))).Request!;
        await _store.ClaimApprovalAsync(first.Id, "tester", null, Ct);
        await AskAsync(RequestKinds.Merge, "{}", RequesterKinds.Chat, first.RequesterId);

        await _store.RevertToPendingAsync(first.Id, "CI has not finished.", Ct);

        var stored = await StoredAsync(first.Id);
        Assert.Equal((RequestStates.Stale, null, null), (stored.State, stored.DecidedBy, stored.DecidedByKind));
    }

    [Fact]
    public async Task Of_two_people_approving_the_same_request_at_once_only_one_acts()
    {
        var created = await AskMergeAsync();
        RequestDecision? second = null;
        _manager.Setup(m => m.MergePullRequestAsync(It.IsAny<WorkItemActor>(), Item, true, "abc")).Returns(async () =>
        {
            second = await _service.ApproveAsync(created.Id, WorkItemActor.Human("grace"), Ct);
            return new MergePullRequestResult(true, null, true, null);
        });

        var first = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, first.Outcome);
        Assert.Equal(RequestDecisionOutcome.NotPending, second!.Outcome);
        _manager.Verify(m => m.MergePullRequestAsync(It.IsAny<WorkItemActor>(), Item, true, "abc"), Times.Once);
        Assert.Equal("tester", (await StoredAsync(created.Id)).DecidedBy);
    }

    [Fact]
    public async Task Pr_comment_and_merge_requests_go_stale_when_their_run_ends_and_not_when_another_one_does()
    {
        var run = Guid.NewGuid();
        var comment = (await AskAsync(RequestKinds.PrComment, new RequestPayloads.PrComment(run, "w1", PrQueuedWrite.Reply, "1", "x").ToJson(), RequesterKinds.Run, run)).Request!;
        var merge = await AskMergeAsync();
        var runs = new Mock<ILoopRunStore>();
        runs.Setup(r => r.GetByIdAsync(run)).ReturnsAsync(new LoopRun { Id = run, WorkItemId = Item, PrUrl = "https://example.test/pr/1" });
        var services = new ServiceCollection().AddSingleton<IRequestEvents>(_events).AddSingleton<ILoopRunStore>(runs.Object).BuildServiceProvider();
        var feed = new WorkItemChangeFeed();
        var recorder = new RequestChangeRecorder(feed, services.GetRequiredService<IServiceScopeFactory>());
        await recorder.StartAsync(Ct);

        await feed.PublishAsync(new WorkItemChange(Item, Guid.NewGuid(), WorkItemChangeKind.Completed));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(comment.Id)).State);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(merge.Id)).State);
        await feed.PublishAsync(new WorkItemChange(Item, run, WorkItemChangeKind.Failed, "boom"));

        Assert.Equal((RequestStates.Stale, RequestStates.Stale), ((await StoredAsync(comment.Id)).State, (await StoredAsync(merge.Id)).State));
    }

    [Fact]
    public async Task A_run_held_by_the_capacity_gate_keeps_its_open_pr_comment_and_merge_requests_and_a_stop_stales_them_and_drops_the_held_write()
    {
        var parked = await ParkedOnTheAskAsync();
        var run = await _db.Context.LoopRuns.SingleAsync(r => r.Id == parked.Run, Ct);
        run.PrUrl = "https://example.test/pr/1";
        await _db.Context.SaveChangesAsync(Ct);
        var open = parked.Asked;
        var comment = (await AskAsync(RequestKinds.PrComment, new RequestPayloads.PrComment(run.Id, "w1", PrQueuedWrite.Reply, "1", "x").ToJson(), RequesterKinds.Run, run.Id)).Request!;
        var merge = await AskMergeAsync();
        await _db.LoopRuns.TrySetPrCommentQueueAsync(run.Id, null, PrCommentQueueJson.Serialize([
            new PrQueuedWrite("w1", PrQueuedWrite.Reply, "1", "x", null, null, DateTime.UtcNow, SourceHash: "h", RequestId: comment.Id)]));
        var services = new ServiceCollection().AddSingleton<IRequestEvents>(_events).AddSingleton<ILoopRunStore>(_db.LoopRuns).BuildServiceProvider();
        var feed = new WorkItemChangeFeed();
        await new RequestChangeRecorder(feed, services.GetRequiredService<IServiceScopeFactory>()).StartAsync(Ct);

        await feed.PublishAsync(new WorkItemChange(Item, run.Id, WorkItemChangeKind.StatusChanged, "Waiting for AI capacity", Status: RemoteWorkItemStatus.WaitingForIld));

        foreach (var r in new[] { open, comment, merge }) Assert.Equal(RequestStates.Pending, (await StoredAsync(r.Id)).State);
        Assert.Single(PrCommentQueueJson.TryParse(await _db.LoopRuns.GetPrCommentQueueAsync(run.Id)));

        await feed.PublishAsync(new WorkItemChange(Item, run.Id, WorkItemChangeKind.StatusChanged, "Run cancelled: stopped"));

        foreach (var r in new[] { open, comment, merge }) Assert.Equal(RequestStates.Stale, (await StoredAsync(r.Id)).State);
        Assert.Empty(PrCommentQueueJson.TryParse(await _db.LoopRuns.GetPrCommentQueueAsync(run.Id)));
    }

    // ---- merge ----

    private async Task<Request> AskMergeAsync(string head = "abc")
        => (await AskAsync(RequestKinds.Merge, new RequestPayloads.Merge("https://example.test/pr/1", head, true).ToJson(), RequesterKinds.Chat, snapshot: new RequestPayloads.MergeSnapshot(head).ToJson())).Request!;

    [Fact]
    public async Task Approving_a_merge_request_merges_the_pinned_commit_through_the_gate_as_the_person()
    {
        var created = await AskMergeAsync();
        _manager.Setup(m => m.MergePullRequestAsync(TestActors.Human, Item, true, "abc")).ReturnsAsync(new MergePullRequestResult(true, null, true, null));

        var decision = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal("https://example.test/pr/1", decision.Request!.Outcome);
    }

    [Theory]
    [InlineData(RequestKinds.Merge, false)]
    [InlineData(RequestKinds.ControlRun, false)]
    [InlineData(RequestKinds.Merge, true)]
    [InlineData(RequestKinds.ControlRun, true)]
    public async Task A_request_approved_while_a_run_is_held_stays_pending_and_says_so(string kind, bool beingRemoved)
    {
        var run = Guid.NewGuid();
        Exception held = beingRemoved ? new RunBeingRemovedException() : new AgentTerminalOpenException();
        var control = new Mock<IRunControl>();
        control.Setup(c => c.ResumeAsync(It.IsAny<WorkItemActor>(), Item, run)).ThrowsAsync(held);
        _manager.Setup(m => m.MergePullRequestAsync(TestActors.Human, Item, true, "abc")).ThrowsAsync(held);
        var service = new RequestService(
            _store, _events, _manager.Object, _tracker.Object, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns,
            services: new ServiceCollection().AddSingleton(control.Object).BuildServiceProvider());
        var created = kind == RequestKinds.Merge
            ? await AskMergeAsync()
            : (await AskAsync(kind, new RequestPayloads.ControlRun(RequestPayloads.ControlRunActions.Resume, run, null, null).ToJson(), RequesterKinds.Chat)).Request!;

        var decision = await service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal((RequestDecisionOutcome.StillPending, beingRemoved ? null : AgentTerminalOpenException.Code), (decision.Outcome, decision.Code));
        Assert.Equal(held.Message, decision.Error);
        Assert.Equal(RequestStates.Pending, (await StoredAsync(created.Id)).State);
    }

    // The removal can fail and leave the run parked, so the no must still be there to deliver.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_decision_on_an_open_pr_request_made_while_the_run_is_being_removed_stays_pending(bool approve)
    {
        var parked = await ParkedOnTheAskAsync();
        _manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(Item, parked.Run, parked.Visit, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<WorkItemActor?>(), true))
            .ThrowsAsync(new RunBeingRemovedException());

        var decision = approve
            ? await _service.ApproveAsync(parked.Asked.Id, TestActors.Human, Ct)
            : await _service.RejectAsync(parked.Asked.Id, "no", TestActors.Human, Ct);

        Assert.Equal((RequestDecisionOutcome.StillPending, null), (decision.Outcome, decision.Code));
        Assert.Equal(RequestStates.Pending, (await StoredAsync(parked.Asked.Id)).State);
    }

    [Fact]
    public async Task A_merge_whose_gate_is_not_met_leaves_the_request_pending_with_the_reason_and_can_be_approved_again()
    {
        var created = await AskMergeAsync();
        _manager.SetupSequence(m => m.MergePullRequestAsync(TestActors.Human, Item, true, "abc"))
            .ReturnsAsync(new MergePullRequestResult(false, "CI has not finished on the pull request.", false, null))
            .ReturnsAsync(new MergePullRequestResult(true, null, false, null));

        var first = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, first.Outcome);
        Assert.Equal((RequestStates.Pending, "CI has not finished on the pull request."), (first.Request!.State, first.Request.Reason));
        Assert.Null(first.Request.DecidedBy);
        Assert.Equal(RequestDecisionOutcome.Approved, (await _service.ApproveAsync(created.Id, TestActors.Human, Ct)).Outcome);
    }

    [Fact]
    public async Task A_merge_request_whose_head_moved_or_pull_request_closed_goes_stale()
    {
        var created = await AskMergeAsync();
        _manager.Setup(m => m.MergePullRequestAsync(TestActors.Human, Item, true, "abc"))
            .ReturnsAsync(new MergePullRequestResult(false, "The pull request's head moved past the commit that was asked to be merged.", false, null) { NoLongerHolds = true });

        var decision = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Contains("head moved", decision.Request!.FailureMessage);
    }

    [Fact]
    public async Task A_chat_that_asks_again_is_not_told_its_earlier_request_went_stale()
    {
        var chat = Guid.NewGuid();
        var first = (await AskAsync(RequestKinds.Merge, "{}", RequesterKinds.Chat, chat)).Request!;

        await AskAsync(RequestKinds.Merge, "{}", RequesterKinds.Chat, chat);

        Assert.Equal(RequestStates.Stale, (await StoredAsync(first.Id)).State);
        Assert.Empty(_published);
        _notifier.Verify(n => n.RequestDecidedAsync(first.Id, RequestKinds.Merge, Item, RequestStates.Stale), Times.Once);
    }

    [Fact]
    public async Task A_merge_whose_gate_is_not_met_after_the_chat_asked_again_goes_stale_instead_of_back_to_pending()
    {
        var chat = Guid.NewGuid();
        var first = (await AskAsync(RequestKinds.Merge, new RequestPayloads.Merge("https://example.test/pr/1", "abc", true).ToJson(), RequesterKinds.Chat, chat)).Request!;
        _manager.Setup(m => m.MergePullRequestAsync(TestActors.Human, Item, true, "abc")).Returns(async () =>
        {
            await AskAsync(RequestKinds.Merge, "{}", RequesterKinds.Chat, chat);
            return new MergePullRequestResult(false, "CI has not finished on the pull request.", false, null);
        });

        var decision = await _service.ApproveAsync(first.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Stale, decision.Outcome);
        Assert.Single(await _store.ListAsync(new RequestQuery(Item, State: RequestStates.Pending), Ct));
    }

    [Fact]
    public async Task A_pending_merge_request_goes_stale_when_the_pull_request_is_merged_some_other_way()
    {
        var created = await AskMergeAsync();

        await _events.StaleAsync(RequestKinds.Merge, Item, _ => true, "The pull request was merged.", Ct);

        Assert.Equal((RequestStates.Stale, "The pull request was merged."), ((await StoredAsync(created.Id)).State, (await StoredAsync(created.Id)).Reason));
    }

    // ---- the agent routes: Merge and Issue comments, each under Ask and Allow ----

    private static JsonElement Json(object? value) => JsonSerializer.SerializeToElement(value);

    private AgentControllers AgentAs(AgentTokenSource source, Guid id)
    {
        var sessions = AgentSessions.Resolver(_db, _manager.Object);
        var controller = new AgentControllers(
            _manager.Object, new Mock<ILoopTemplateManager>().Object, _db.LoopRuns, _db.Context, new Mock<IWorkItemPreview>().Object,
            sessions, AgentSessions.Actors(_db, _manager.Object));
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = AgentTokenTestExtensions.AgentPrincipal(source, id) },
        };
        return controller;
    }

    private async Task<Guid> SeedRunAsync(string reason = HumanFeedbackReasons.PrAwaitingMerge)
    {
        var template = new LoopTemplate { Id = Guid.NewGuid(), Name = "t" };
        var version = new LoopTemplateVersion { Id = Guid.NewGuid(), LoopTemplateId = template.Id, VersionNumber = 1, CreatedAt = DateTime.UtcNow };
        var run = new LoopRun
        {
            Id = Guid.NewGuid(), WorkItemId = Item, LoopTemplateVersionId = version.Id, Status = LoopRunStatus.WaitingHuman,
            HumanFeedbackReason = reason, RecoveryPolicy = RecoveryPolicy.AutoResume,
        };
        _db.Context.AddRange(template, version, run);
        await _db.Context.SaveChangesAsync(Ct);
        return run.Id;
    }

    private void ItemWith(WorkItemPermissionState merge, WorkItemPermissionState issueComments, Guid? run = null)
        => _manager.Setup(m => m.GetWorkItemAsync(Item)).ReturnsAsync(new WorkItemView
        {
            Id = Item, CurrentLoopRunId = run, IssueUrl = "https://example.test/i/1", PrUrl = "https://example.test/pr/1",
            Permissions = new RemoteWorkItemPermissions
            {
                OpenPr = RemoteWorkItemPermissionState.Allow,
                Merge = ToRemote(merge),
                PrComments = RemoteWorkItemPermissionState.Allow,
                IssueComments = ToRemote(issueComments),
                CreateWorkItems = RemoteWorkItemPermissionState.Ask,
            },
        });

    private static RemoteWorkItemPermissionState ToRemote(WorkItemPermissionState s)
        => s == WorkItemPermissionState.Allow ? RemoteWorkItemPermissionState.Allow : RemoteWorkItemPermissionState.Ask;

    [Fact]
    public async Task A_merge_call_under_Ask_creates_a_request_pinned_to_the_head_and_merges_nothing()
    {
        var run = await SeedRunAsync();
        var grant = await SeedGrantAsync(ActorScope.All);
        ItemWith(WorkItemPermissionState.Ask, WorkItemPermissionState.Ask, run);
        _manager.Setup(m => m.ReadPullRequestHeadAsync(Item)).ReturnsAsync(new PullRequestHeadRead("https://example.test/pr/1", "abc", null));
        var result = await AgentAs(AgentTokenSource.Grant, grant).RunControl.MergePullRequest(Item, Asker);

        var accepted = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(202, accepted.StatusCode);
        Assert.Contains("request created", Json(accepted.Value).GetProperty("note").GetString());
        var stored = Assert.Single(await _store.ListAsync(new RequestQuery(Item, Kind: RequestKinds.Merge), Ct));
        Assert.Equal(("{\"headSha\":\"abc\"}", RequesterKinds.Grant, grant), (stored.Snapshot, stored.RequesterKind, stored.RequesterId));
        Assert.Equal("abc", RequestPayloads.Merge.Read(stored.Payload).HeadSha);
        _manager.Verify(m => m.MergeGreenPullRequestAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task A_merge_call_under_Allow_merges_at_once_and_creates_no_request()
    {
        var run = await SeedRunAsync();
        var grant = await SeedGrantAsync(ActorScope.All);
        ItemWith(WorkItemPermissionState.Allow, WorkItemPermissionState.Ask, run);
        _manager.Setup(m => m.MergeGreenPullRequestAsync(It.IsAny<WorkItemActor>(), Item, true)).ReturnsAsync(new MergePullRequestResult(true, null, true, null));

        var result = await AgentAs(AgentTokenSource.Grant, grant).RunControl.MergePullRequest(Item, Asker);

        Assert.IsType<OkObjectResult>(result);
        Assert.Empty(await _store.ListAsync(new RequestQuery(Item), Ct));
    }

    [Fact]
    public async Task A_merge_call_under_Ask_keeps_the_refusal_of_a_run_that_is_not_parked_on_its_pull_request()
    {
        var run = await SeedRunAsync(HumanFeedbackReasons.OpenPrAwaitingApproval);
        var grant = await SeedGrantAsync(ActorScope.All);
        ItemWith(WorkItemPermissionState.Ask, WorkItemPermissionState.Ask, run);

        var result = await AgentAs(AgentTokenSource.Grant, grant).RunControl.MergePullRequest(Item, Asker);

        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(result).StatusCode);
        Assert.Empty(await _store.ListAsync(new RequestQuery(Item), Ct));
    }

    [Fact]
    public async Task An_issue_comment_under_Allow_is_posted_at_once_and_under_Ask_becomes_a_request()
    {
        var run = await SeedRunAsync();
        _tracker.Setup(t => t.CommentAsync(It.IsAny<Guid?>(), "https://example.test/i/1", "hello", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RemoteIssueCommentResult(true, "https://example.test/c/9", null));
        var agent = AgentAs(AgentTokenSource.Run, run);

        ItemWith(WorkItemPermissionState.Ask, WorkItemPermissionState.Allow, run);
        var allowed = Assert.IsType<OkObjectResult>(await agent.Issues.CommentOnIssue(Item, new AgentIssueCommentRequest { Body = "hello" }, Asker, _tracker.Object, Ct));
        Assert.Equal("https://example.test/c/9", Json(allowed.Value).GetProperty("url").GetString());
        Assert.Empty(await _store.ListAsync(new RequestQuery(Item), Ct));

        ItemWith(WorkItemPermissionState.Ask, WorkItemPermissionState.Ask, run);
        var asked = Assert.IsAssignableFrom<ObjectResult>(await agent.Issues.CommentOnIssue(Item, new AgentIssueCommentRequest { Body = "hello" }, Asker, _tracker.Object, Ct));
        Assert.Equal(202, asked.StatusCode);
        Assert.Single(await _store.ListAsync(new RequestQuery(Item, State: RequestStates.Pending), Ct));
        _tracker.Verify(t => t.CommentAsync(It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ---- the two kinds an actor's Ask makes: create a work item, control a run ----

    [Fact]
    public async Task Approving_a_create_request_creates_the_work_item_in_the_backlog_for_the_one_who_asked()
    {
        var repository = Guid.NewGuid();
        var chat = Guid.NewGuid();
        var created = (await AskAsync(RequestKinds.CreateWorkItem,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", repository, ["bug"], null, null, null, null).ToJson(), RequesterKinds.Chat, chat, workItem: Item)).Request!;
        _manager.Setup(m => m.CreateWorkItemAsync(It.IsAny<WorkItemActor>(), "Fix it", "Details", repository, null, It.IsAny<IEnumerable<string>?>(),
            chat, null, null, null, null, null, It.IsAny<string?>())).ReturnsAsync("WI-9");

        var decision = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Equal("Created work item WI-9", decision.Request!.Outcome);
    }

    [Fact]
    public async Task Approving_a_queue_request_moves_the_work_item_into_the_queue_as_the_person()
    {
        var created = (await AskAsync(RequestKinds.ControlRun, new RequestPayloads.ControlRun(RequestPayloads.ControlRunActions.Queue, null, null, null).ToJson(), RequesterKinds.Grant)).Request!;
        _manager.Setup(m => m.MoveAsync(It.IsAny<WorkItemActor>(), Item, RemoteWorkItemStatus.WorkQueue)).ReturnsAsync(true);

        var decision = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        _manager.Verify(m => m.MoveAsync(It.Is<WorkItemActor>(a => a.Username == TestActors.Human.Username), Item, RemoteWorkItemStatus.WorkQueue), Times.Once);
    }

    [Fact]
    public async Task Approving_a_queue_request_for_an_item_without_a_loop_goes_stale_with_the_reason()
    {
        var created = (await AskAsync(RequestKinds.ControlRun, new RequestPayloads.ControlRun(RequestPayloads.ControlRunActions.Queue, null, null, null).ToJson(), RequesterKinds.Grant)).Request!;
        _manager.Setup(m => m.MoveAsync(It.IsAny<WorkItemActor>(), Item, RemoteWorkItemStatus.WorkQueue)).ThrowsAsync(new LoopRequiredException());

        await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        var stored = await StoredAsync(created.Id);
        Assert.Equal((RequestStates.Stale, LoopRequiredException.Text), (stored.State, stored.FailureMessage));
    }

    [Fact]
    public async Task Approving_a_start_request_starts_the_work_item_through_run_control()
    {
        var runControl = new Mock<IRunControl>();
        runControl.Setup(r => r.StartAsync(It.IsAny<WorkItemActor>(), Item, It.IsAny<CancellationToken>())).ReturnsAsync(RunControlOutcome.Done);
        var services = new ServiceCollection().AddSingleton(runControl.Object).BuildServiceProvider();
        var service = new RequestService(
            _store, _events, _manager.Object, _tracker.Object, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, new Mock<ILoopRunStore>().Object, services: services);
        var created = (await AskAsync(RequestKinds.ControlRun, new RequestPayloads.ControlRun(RequestPayloads.ControlRunActions.Start, null, null, null).ToJson(), RequesterKinds.Chat)).Request!;

        var decision = await service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        runControl.Verify(r => r.StartAsync(It.IsAny<WorkItemActor>(), Item, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task A_control_request_the_run_refuses_is_not_approved_and_says_why()
    {
        var runControl = new Mock<IRunControl>();
        runControl.Setup(r => r.StartAsync(It.IsAny<WorkItemActor>(), Item, It.IsAny<CancellationToken>())).ReturnsAsync(RunControlOutcome.Refused("Not ready."));
        var services = new ServiceCollection().AddSingleton(runControl.Object).BuildServiceProvider();
        var service = new RequestService(
            _store, _events, _manager.Object, _tracker.Object, new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, new Mock<ILoopRunStore>().Object, services: services);
        var created = (await AskAsync(RequestKinds.ControlRun, new RequestPayloads.ControlRun(RequestPayloads.ControlRunActions.Start, null, null, null).ToJson(), RequesterKinds.Chat)).Request!;

        var decision = await service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.NotEqual(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Contains("Not ready.", decision.Request?.Outcome ?? decision.Error ?? string.Empty);
    }

    [Fact]
    public async Task A_create_request_whose_dependency_cannot_be_added_still_finishes_with_the_item_created_once()
    {
        var repository = Guid.NewGuid();
        var created = (await AskAsync(RequestKinds.CreateWorkItem,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", repository, null, ["WI-5", "WI-6", "WI-7"], null, null, null).ToJson(), RequesterKinds.Chat, Guid.NewGuid())).Request!;
        _manager.Setup(m => m.CreateWorkItemAsync(It.IsAny<WorkItemActor>(), "Fix it", "Details", repository, null, It.IsAny<IEnumerable<string>?>(),
            It.IsAny<Guid?>(), null, null, null, null, null, It.IsAny<string?>())).ReturnsAsync("WI-9");
        _manager.Setup(m => m.AddDependencyAsync(It.IsAny<WorkItemActor>(), "WI-9", "WI-5")).ReturnsAsync(false);
        _manager.Setup(m => m.AddDependencyAsync(It.IsAny<WorkItemActor>(), "WI-9", "WI-6")).ThrowsAsync(new HttpRequestException("down"));
        _manager.Setup(m => m.AddDependencyAsync(It.IsAny<WorkItemActor>(), "WI-9", "WI-7")).ReturnsAsync(true);

        var decision = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);
        var again = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.NotEqual(RequestStates.Pending, decision.Request!.State);
        Assert.Contains("Created work item WI-9", decision.Request.Outcome);
        Assert.Contains("WI-5", decision.Request.Outcome);
        Assert.Contains("WI-6", decision.Request.Outcome);
        Assert.DoesNotContain("WI-7", decision.Request.Outcome);
        Assert.NotEqual(RequestDecisionOutcome.Approved, again.Outcome);
        _manager.Verify(m => m.CreateWorkItemAsync(It.IsAny<WorkItemActor>(), "Fix it", "Details", repository, null, It.IsAny<IEnumerable<string>?>(),
            It.IsAny<Guid?>(), null, null, null, null, null, It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task A_create_request_whose_dependency_times_out_after_the_item_exists_ends_approved_naming_it()
    {
        var repository = Guid.NewGuid();
        var created = (await AskAsync(RequestKinds.CreateWorkItem,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", repository, null, ["WI-5"], null, null, null).ToJson(), RequesterKinds.Chat, Guid.NewGuid())).Request!;
        _manager.Setup(m => m.CreateWorkItemAsync(It.IsAny<WorkItemActor>(), "Fix it", "Details", repository, null, It.IsAny<IEnumerable<string>?>(),
            It.IsAny<Guid?>(), null, null, null, null, null, It.IsAny<string?>())).ReturnsAsync("WI-9");
        _manager.Setup(m => m.AddDependencyAsync(It.IsAny<WorkItemActor>(), "WI-9", "WI-5")).ThrowsAsync(new TaskCanceledException("timeout"));

        var decision = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);
        var again = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Contains("Created work item WI-9", decision.Request!.Outcome);
        Assert.Contains("WI-5", decision.Request.Outcome);
        Assert.NotEqual(RequestDecisionOutcome.Approved, again.Outcome);
        _manager.Verify(m => m.CreateWorkItemAsync(It.IsAny<WorkItemActor>(), "Fix it", "Details", repository, null, It.IsAny<IEnumerable<string>?>(),
            It.IsAny<Guid?>(), null, null, null, null, null, It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task A_create_request_whose_create_call_times_out_says_the_item_may_exist_and_stays_pending()
    {
        var created = (await AskAsync(RequestKinds.CreateWorkItem,
            new RequestPayloads.CreateWorkItem("Fix it", "Details", Guid.NewGuid(), null, null, null, null, null).ToJson(), RequesterKinds.Chat, Guid.NewGuid())).Request!;
        _manager.Setup(m => m.CreateWorkItemAsync(It.IsAny<WorkItemActor>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<IEnumerable<string>?>(),
            It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<RemoteWorkItemPermissions?>(), It.IsAny<string?>())).ThrowsAsync(new TaskCanceledException("timeout"));

        var decision = await _service.ApproveAsync(created.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.StillPending, decision.Outcome);
        Assert.Contains("may have been created", decision.Error);
        Assert.DoesNotContain("nothing was created", decision.Error);
    }
}
