using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ILD.Tests;

/// <summary>
/// The PR comments permission (ADR-0047, ADR-0048). Allow is the queue as it always was: queued, sent at the PR node's
/// next visit unless a person drops it. Ask makes each queued write a request; approving it releases the write to the
/// next drain and sends nothing itself, and a write that is not approved is never sent.
/// </summary>
public sealed class PrCommentsPermissionTests : IDisposable
{
    private const string CloneUrl = "https://example.com/owner/repo.git";
    private const string RepoUrl = "https://example.com/owner/repo";
    private const string PrUrl = "https://example.com/owner/repo/pull/42";
    private const string Head = "c19dc2d1237a7d283e38346ec952c60f762cca2e";
    private const string Body = "this allocation is wrong";

    private readonly TestDb _db = new();
    private readonly PrNodeBuilder _node = new(cloneUrl: CloneUrl);
    private readonly Mock<IEventLogService> _eventLog = new();
    private readonly Mock<IRunNotifier> _runNotifier = new();
    private readonly List<(EventType Type, string Data)> _logged = [];
    private readonly List<(string Kind, string Target)> _written = [];
    private readonly IRequestStore _store;
    private readonly ILoopRunStore _runs;
    private readonly RequestService _requests;
    private readonly PrReviewService _agent;

    public PrCommentsPermissionTests()
    {
        _node.Run.PrUrl = PrUrl;
        _node.Run.CurrentNodeId = _node.Node.Id;
        PrRunSeed.Seed(_db, prUrl: PrUrl, workItemId: "WI-1", currentNodeId: _node.Node.Id, id: _node.Run.Id);

        _node.Remote.Setup(r => r.GetPullRequestReviewLedgerAsync(RepoUrl, "42")).ReturnsAsync(new RemotePrReviewLedger(
            Array.Empty<RemotePrReviewSummary>(),
            new[] { Item("4049159495", "PRRT_t1"), Item("4051372317", "PRRT_t2") },
            Head, null));
        _node.Remote.Setup(r => r.SupportsThreadResolutionAsync(RepoUrl)).ReturnsAsync(true);
        _node.Remote.Setup(r => r.ReplyToReviewThreadAsync(CloneUrl, "42", It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string, string>((_, _, target, _) => _written.Add((PrQueuedWrite.Reply, target)))
            .ReturnsAsync(new RemotePrWriteResult(true, "4053396920", null));
        _node.Remote.Setup(r => r.ResolveReviewThreadAsync(CloneUrl, "42", It.IsAny<string>()))
            .Callback<string, string, string>((_, _, target) => _written.Add((PrQueuedWrite.Resolve, target)))
            .ReturnsAsync(new RemotePrWriteResult(true, "t1", null));
        _node.Remote.Setup(r => r.CreatePullRequestCommentAsync(CloneUrl, "42", It.IsAny<string>()))
            .Callback<string, string, string>((_, _, _) => _written.Add((PrQueuedWrite.Comment, string.Empty)))
            .ReturnsAsync(new RemotePrWriteResult(true, "5000000001", null));
        _eventLog.Setup(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .Callback<Guid, EventType, string, Guid?, Guid?, string?>((_, type, data, _, _, _) => _logged.Add((type, data)))
            .ReturnsAsync(1);

        _runs = new LoopRunStore(_db.Fresh());
        _store = new RequestStore(_db.Fresh());
        var events = new RequestEvents(_store, new Mock<IWorkItemNotifier>().Object);
        _requests = new RequestService(
            _store, events, _node.WorkItems.Object, new Mock<IIssueTracker>().Object, new Mock<IGlobalVariableStore>().Object,
            new Mock<ILoopTemplateManager>().Object, _runs, _runNotifier.Object, _eventLog.Object);
        var sessions = new Mock<IAgentSessionResolver>();
        sessions.Setup(s => s.StampAsync(It.IsAny<AgentRequester>())).ReturnsAsync(new RequestStamp(null, null, null, null, null));
        _agent = new PrReviewService(
            _runs, _node.Remote.Object, events: _eventLog.Object,
            requests: _requests, asker: new RequestAsker(_requests, sessions.Object, _runs), workItems: _node.WorkItems.Object);

        Permission(RemoteWorkItemPermissionState.Allow);
    }

    public void Dispose() => _db.Dispose();

    private static RemotePrReviewItem Item(string commentId, string threadId)
        => new("review", commentId, threadId, "r1", "src/A.cs", 10, Body, "Copilot", Head, DateTime.UtcNow, false, false);

    private Guid RunId => _node.Run.Id;

    private void Permission(RemoteWorkItemPermissionState state)
        => _node.WorkItem.Permissions = new RemoteWorkItemPermissions { PrComments = state, OpenPr = RemoteWorkItemPermissionState.Allow };

    private string? Row => PrRunSeed.QueueOf(_db, RunId);

    private IReadOnlyList<PrQueuedWrite> Queue => PrCommentQueueJson.TryParse(Row);

    private async Task<Request> RequestOfAsync(PrQueuedWrite write)
        => (await _store.GetAsync(write.RequestId!.Value, Ct))!;

    private async Task<Request> RequestOfAsync(string? writeId)
        => await RequestOfAsync(Queue.Single(q => q.Id == writeId));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<string> ReplyAsync(string commentId = "4049159495")
    {
        var queued = await _agent.ReplyAsync("WI-1", commentId, "That compiles.", RunId);
        Assert.True(queued.Ok, queued.Message);
        return queued.Id!;
    }

    private async Task DrainAsync()
    {
        _node.Runs = new LoopRunStore(_db.Fresh());
        _node.RequestStore = new RequestStore(_db.Fresh());
        _node.Requests = _requests;
        _node.Events = _eventLog.Object;
        await _node.RunAsync();
    }

    // ---- A chat's override of the item's Ask (ADR-0052) ----

    [Fact]
    public async Task A_write_cleared_by_the_actor_is_queued_with_no_request_and_the_pr_node_sends_it_though_the_item_asks()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var queued = await _agent.ReplyAsync("WI-1", "4049159495", "That compiles.", RunId, gate: PrWriteGate.Cleared);
        Assert.True(queued.Ok, queued.Message);

        var write = Assert.Single(Queue);
        Assert.True(write.ClearedByActor);
        Assert.Null(write.RequestId);
        Assert.Empty(await _store.ListAsync(new RequestQuery(Kind: RequestKinds.PrComment), Ct));

        await DrainAsync();

        Assert.Equal([(PrQueuedWrite.Reply, "4049159495")], _written);
        Assert.Empty(await _store.ListAsync(new RequestQuery(Kind: RequestKinds.PrComment), Ct));
        Assert.Null(Row);
    }

    [Fact]
    public async Task A_cleared_write_goes_out_beside_one_the_switch_holds_and_that_one_still_waits()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var cleared = await _agent.CommentAsync("WI-1", "From the chat.", RunId, gate: PrWriteGate.Cleared);
        Assert.True(cleared.Ok, cleared.Message);
        await ReplyAsync("4049159495");

        await DrainAsync();

        Assert.Equal([(PrQueuedWrite.Comment, string.Empty)], _written);
        var held = Assert.Single(Queue);
        Assert.Equal(PrQueuedWrite.Reply, held.Kind);
        Assert.Equal(RequestStates.Pending, (await RequestOfAsync(held)).State);
    }

    // ---- Allow: the queue as it always was ----

    [Fact]
    public async Task Under_allow_a_write_is_queued_with_no_request_and_the_pr_node_sends_it()
    {
        await ReplyAsync();

        Assert.Null(Queue.Single().RequestId);
        Assert.Empty(await _store.ListAsync(new RequestQuery(Kind: RequestKinds.PrComment), Ct));

        await DrainAsync();

        Assert.Equal([(PrQueuedWrite.Reply, "4049159495")], _written);
        Assert.Null(Row);
    }

    [Fact]
    public async Task Under_allow_a_person_can_still_drop_a_write_and_it_is_never_sent()
    {
        var id = await ReplyAsync();

        Assert.True(await _agent.DropQueuedAsync(RunId, id, TestActors.Human));
        await DrainAsync();

        Assert.Empty(_written);
        Assert.Null(Row);
    }

    // ---- Ask: each write is a request ----

    [Fact]
    public async Task Under_ask_a_queued_write_is_a_pending_request_and_says_approving_only_releases_it()
    {
        Permission(RemoteWorkItemPermissionState.Ask);

        var queued = await _agent.ReplyAsync("WI-1", "4049159495", "That compiles.", RunId);

        Assert.True(queued.Ok);
        Assert.Contains("Request created", queued.Message, StringComparison.Ordinal);
        Assert.Contains("does not send it", queued.Message, StringComparison.Ordinal);
        var write = Queue.Single();
        var request = await RequestOfAsync(write);
        Assert.Equal((RequestKinds.PrComment, RequestStates.Pending, RequesterKinds.Run, RunId), (request.Kind, request.State, request.RequesterKind, request.RequesterId));
        Assert.Equal(RequestTargets.PrComment(RunId, write.Id), request.TargetKey);
        var payload = RequestPayloads.PrComment.Read(request.Payload);
        Assert.Equal((RunId, write.Id, PrQueuedWrite.Reply, "4049159495"), (payload.RunId, payload.WriteId, payload.Kind, payload.Target));
    }

    [Fact]
    public async Task Under_ask_the_pr_node_sends_nothing_that_waits_for_a_decision_and_leaves_it_queued()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        await ReplyAsync();
        await _agent.ResolveAsync("WI-1", "PRRT_t1", RunId);

        await DrainAsync();

        Assert.Empty(_written);
        Assert.Equal(2, Queue.Count);
        Assert.All(Queue, q => Assert.NotNull(q.RequestId));
    }

    [Fact]
    public async Task Approving_sends_nothing_it_releases_the_write_to_the_next_drain()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        await ReplyAsync();
        var request = await RequestOfAsync(Queue.Single());

        var decision = await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        Assert.Contains("PR node's next visit", decision.Request!.Outcome, StringComparison.Ordinal);
        Assert.Empty(_written);
        Assert.Single(Queue);

        await DrainAsync();

        Assert.Equal([(PrQueuedWrite.Reply, "4049159495")], _written);
        Assert.Null(Row);
    }

    [Fact]
    public async Task Approving_tells_the_run_its_queue_changed_so_an_open_dialog_moves_the_line()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        await ReplyAsync();
        var request = await RequestOfAsync(Queue.Single());
        _runNotifier.Invocations.Clear();

        await _requests.ApproveAsync(request.Id, TestActors.Human, Ct);

        _runNotifier.Verify(n => n.PrQueueChangedAsync(RunId), Times.Once);
    }

    [Fact]
    public async Task The_drain_sends_only_the_approved_writes_and_leaves_the_pending_one_queued()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var approved = await ReplyAsync("4049159495");
        var pending = await ReplyAsync("4051372317");
        await _requests.ApproveAsync((await RequestOfAsync(approved)).Id, TestActors.Human, Ct);

        await DrainAsync();

        Assert.Equal([(PrQueuedWrite.Reply, "4049159495")], _written);
        var left = Assert.Single(Queue);
        Assert.Equal(pending, left.Id);
        Assert.Equal(RequestStates.Pending, (await RequestOfAsync(left)).State);
    }

    [Fact]
    public async Task A_rejected_write_is_removed_never_sent_and_its_requester_is_told()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        await ReplyAsync();
        var request = await RequestOfAsync(Queue.Single());

        var decision = await _requests.RejectAsync(request.Id, "not like that", TestActors.Human, Ct);

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        Assert.Null(Row);

        await DrainAsync();

        Assert.Empty(_written);
    }

    [Fact]
    public async Task A_rejection_that_lands_just_before_the_drain_still_stops_the_write()
    {
        // The request is rejected but the write is still in the queue, as when the rejection and the drain interleave:
        // the drain looks at the request, not at the queue alone.
        Permission(RemoteWorkItemPermissionState.Ask);
        await ReplyAsync();
        var request = await RequestOfAsync(Queue.Single());
        await _store.RejectAsync(request.Id, null, "tester", Ct);

        await DrainAsync();

        Assert.Empty(_written);
        Assert.Single(Queue);
    }

    [Fact]
    public async Task Dropping_a_held_write_rejects_its_request()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var id = await ReplyAsync();
        var request = await RequestOfAsync(id);

        Assert.True(await _agent.DropQueuedAsync(RunId, id, TestActors.Human));

        Assert.Null(Row);
        Assert.Equal(RequestStates.Rejected, (await _store.GetAsync(request.Id, Ct))!.State);
    }

    [Fact]
    public async Task An_approval_goes_stale_when_the_write_is_no_longer_queued_or_its_run_has_ended()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var gone = await ReplyAsync("4049159495");
        var goneRequest = await RequestOfAsync(gone);
        await PrRunSeed.SetQueueAsync(_db, RunId, null);

        var first = await _requests.ApproveAsync(goneRequest.Id, TestActors.Human, Ct);
        Assert.Equal(RequestDecisionOutcome.Stale, first.Outcome);

        var ended = await PrRunSeed.SeedAsync(_db, LoopRunStatus.Completed, PrUrl, "WI-1");
        var payload = new RequestPayloads.PrComment(ended.Id, "w9", PrQueuedWrite.Reply, "4051372317", "Late.");
        var late = (await _requests.CreateAsync(new NewRequest(
            RequestKinds.PrComment, "WI-1", RequestTargets.PrComment(ended.Id, "w9"), payload.ToJson(), null, RequesterKinds.Run, ended.Id, null), Ct)).Request!;

        var second = await _requests.ApproveAsync(late.Id, TestActors.Human, Ct);
        Assert.Equal(RequestDecisionOutcome.Stale, second.Outcome);
        Assert.Contains("ended", second.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Under_ask_no_more_than_twenty_requests_wait_and_the_twenty_first_queues_nothing()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        for (var i = 0; i < Request.MaxWorkItemRequests; i++)
            await FillerAsync(i);

        var refused = await _agent.CommentAsync("WI-1", "one too many", RunId);

        Assert.False(refused.Ok);
        Assert.Contains("requests", refused.Message, StringComparison.Ordinal);
        Assert.Null(Row);
    }

    private Task<RequestCreateResult> FillerAsync(int n)
        => _requests.CreateAsync(new NewRequest(
            RequestKinds.IssueComment, "WI-1", $"filler:{n}", "{}", null, RequesterKinds.Run, Guid.NewGuid(), null), Ct);

    [Fact]
    public async Task A_write_left_without_a_request_after_a_failed_ask_is_asked_about_again_but_one_still_being_asked_is_left()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var stuck = new PrQueuedWrite("w1", PrQueuedWrite.Reply, "4049159495", "stuck", null, null,
            DateTime.UtcNow.AddMinutes(-5), RequestId: PrQueuedWrite.RequestPending);
        var asking = new PrQueuedWrite("w2", PrQueuedWrite.Reply, "4051372317", "asking", null, null,
            DateTime.UtcNow, RequestId: PrQueuedWrite.RequestPending);
        await PrRunSeed.SetQueueAsync(_db, RunId, PrCommentQueueJson.Serialize([stuck, asking]));

        await _requests.HoldQueuedPrWritesAsync("WI-1", Ct);

        var after = Queue;
        Assert.Equal(RequestStates.Pending, (await RequestOfAsync(after.Single(q => q.Id == "w1"))).State);
        Assert.Equal(PrQueuedWrite.RequestPending, after.Single(q => q.Id == "w2").RequestId);
    }

    [Fact]
    public async Task A_write_queued_long_ago_is_not_asked_about_again_while_its_first_asking_is_recent()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var asking = new PrQueuedWrite("w1", PrQueuedWrite.Reply, "4049159495", "queued under allow", null, null,
            DateTime.UtcNow.AddMinutes(-30), RequestId: PrQueuedWrite.RequestPending, AskingSince: DateTime.UtcNow);
        await PrRunSeed.SetQueueAsync(_db, RunId, PrCommentQueueJson.Serialize([asking]));

        await _requests.HoldQueuedPrWritesAsync("WI-1", Ct);

        Assert.Equal(PrQueuedWrite.RequestPending, Assert.Single(Queue).RequestId);
        Assert.Empty(await _store.ListAsync(new RequestQuery(Kind: RequestKinds.PrComment), Ct));
    }

    [Fact]
    public async Task A_write_queued_under_allow_long_ago_is_asked_about_once_when_the_permission_turns_to_ask()
    {
        var old = new PrQueuedWrite("w1", PrQueuedWrite.Reply, "4049159495", "queued under allow", null, null, DateTime.UtcNow.AddMinutes(-30));
        await PrRunSeed.SetQueueAsync(_db, RunId, PrCommentQueueJson.Serialize([old]));
        Permission(RemoteWorkItemPermissionState.Ask);

        await _requests.HoldQueuedPrWritesAsync("WI-1", Ct);
        await _requests.HoldQueuedPrWritesAsync("WI-1", Ct);

        var request = Assert.Single(await _store.ListAsync(new RequestQuery(Kind: RequestKinds.PrComment), Ct));
        Assert.Equal((RequestStates.Pending, request.Id), (request.State, Assert.Single(Queue).RequestId));
    }

    [Fact]
    public async Task Withdrawing_a_held_writes_request_removes_the_write_so_it_is_not_held_for_ever()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        await ReplyAsync();
        var request = await RequestOfAsync(Queue.Single());

        var withdrawn = await _requests.WithdrawAsync(request.Id, RequesterKinds.Run, RunId, Ct);

        Assert.Equal(RequestDecisionOutcome.Withdrawn, withdrawn.Outcome);
        Assert.Null(Row);
    }

    [Fact]
    public async Task An_approval_that_throws_leaves_no_write_held_by_the_stale_request()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        await ReplyAsync();
        var request = await RequestOfAsync(Queue.Single());
        var runs = new Mock<ILoopRunStore>();
        runs.Setup(r => r.GetByIdAsync(RunId)).ThrowsAsync(new InvalidOperationException("database down"));
        runs.Setup(r => r.GetPrCommentQueueAsync(RunId)).Returns(() => _runs.GetPrCommentQueueAsync(RunId));
        runs.Setup(r => r.TrySetPrCommentQueueAsync(RunId, It.IsAny<string?>(), It.IsAny<string?>())).Returns((Guid id, string? expected, string? json) => _runs.TrySetPrCommentQueueAsync(id, expected, json));
        var failing = new RequestService(
            _store, new RequestEvents(_store, new Mock<IWorkItemNotifier>().Object), _node.WorkItems.Object, new Mock<IIssueTracker>().Object,
            new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, runs.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ApproveAsync(request.Id, TestActors.Human, Ct));

        Assert.Equal(RequestStates.Stale, (await _store.GetAsync(request.Id, Ct))!.State);
        Assert.Null(Row);
    }

    [Fact]
    public async Task A_failed_ask_leaves_no_write_behind()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var asker = new Mock<IRequestAsker>();
        asker.Setup(a => a.AskAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<AgentRequester>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));
        var failing = new PrReviewService(_runs, _node.Remote.Object, requests: _requests, asker: asker.Object, workItems: _node.WorkItems.Object);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing.ReplyAsync("WI-1", "4049159495", "x", RunId));

        Assert.Null(Row);
    }

    // ---- an agent can still correct its own write ----

    [Theory]
    [InlineData(RemoteWorkItemPermissionState.Allow)]
    [InlineData(RemoteWorkItemPermissionState.Ask)]
    public async Task An_agent_can_withdraw_its_own_unsent_write_in_both_states(RemoteWorkItemPermissionState state)
    {
        Permission(state);
        var id = await ReplyAsync();
        var request = state == RemoteWorkItemPermissionState.Ask ? await RequestOfAsync(id) : null;

        var withdrawn = await _agent.WithdrawAsync("WI-1", id, RunId, null);

        Assert.True(withdrawn.Ok);
        Assert.Null(Row);
        if (request is not null)
            Assert.Equal(RequestStates.Withdrawn, (await _store.GetAsync(request.Id, Ct))!.State);
        await DrainAsync();
        Assert.Empty(_written);
    }

    [Theory]
    [InlineData(RemoteWorkItemPermissionState.Allow)]
    [InlineData(RemoteWorkItemPermissionState.Ask)]
    public async Task An_agent_can_correct_its_own_write_and_only_the_correction_can_go_out(RemoteWorkItemPermissionState state)
    {
        Permission(state);
        var id = await ReplyAsync();
        var first = state == RemoteWorkItemPermissionState.Ask ? await RequestOfAsync(id) : null;

        var corrected = await _agent.ReplyAsync("WI-1", "4049159495", "On second thought, no.", RunId);

        Assert.Equal(id, corrected.Id);
        var write = Queue.Single();
        Assert.Contains("On second thought", write.Body, StringComparison.Ordinal);
        if (first is not null)
        {
            Assert.Equal(RequestStates.Stale, (await _store.GetAsync(first.Id, Ct))!.State);
            var second = await RequestOfAsync(write);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(RequestStates.Pending, second.State);
            // Approving the one it replaced does nothing: it is no longer pending.
            Assert.Equal(RequestDecisionOutcome.NotPending, (await _requests.ApproveAsync(first.Id, TestActors.Human, Ct)).Outcome);
            await _requests.ApproveAsync(second.Id, TestActors.Human, Ct);
        }

        await DrainAsync();

        Assert.Equal([(PrQueuedWrite.Reply, "4049159495")], _written);
    }

    // ---- changing the permission with writes queued ----

    [Fact]
    public async Task Switching_to_ask_turns_the_unsent_writes_into_requests_and_the_drain_sends_none_of_them()
    {
        var reply = await ReplyAsync("4049159495");
        await _agent.ResolveAsync("WI-1", "PRRT_t2", RunId);
        await _agent.CommentAsync("WI-1", "Rebased.", RunId);
        Assert.All(Queue, q => Assert.Null(q.RequestId));

        Permission(RemoteWorkItemPermissionState.Ask);
        await _requests.HoldQueuedPrWritesAsync("WI-1", Ct);

        Assert.Equal(3, Queue.Count);
        foreach (var write in Queue)
            Assert.Equal(RequestStates.Pending, (await RequestOfAsync(write)).State);
        Assert.Contains(Queue, q => q.Id == reply);

        await DrainAsync();

        Assert.Empty(_written);
        Assert.Equal(3, Queue.Count);
    }

    [Fact]
    public async Task Switching_to_ask_keeps_what_is_already_a_request_and_asks_about_the_rest_once()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var asked = await ReplyAsync("4049159495");
        var before = (await RequestOfAsync(asked)).Id;

        await _requests.HoldQueuedPrWritesAsync("WI-1", Ct);
        await _requests.HoldQueuedPrWritesAsync("WI-1", Ct);

        Assert.Equal(before, Queue.Single().RequestId);
        Assert.Single(await _store.ListAsync(new RequestQuery(Kind: RequestKinds.PrComment), Ct));
    }

    [Fact]
    public async Task Switching_to_ask_removes_the_writes_the_work_item_has_no_room_to_ask_about_and_logs_them()
    {
        var kept = await ReplyAsync("4049159495");
        var lost = await _agent.ResolveAsync("WI-1", "PRRT_t2", RunId);
        for (var i = 0; i < Request.MaxWorkItemRequests - 1; i++)
            await FillerAsync(i);

        Permission(RemoteWorkItemPermissionState.Ask);
        await _requests.HoldQueuedPrWritesAsync("WI-1", Ct);

        Assert.Equal(kept, Queue.Single().Id);
        Assert.Contains(_logged, l => l.Type == EventType.PrQueuedWriteWithdrawn && l.Data.Contains(lost.Id!, StringComparison.Ordinal));

        await DrainAsync();
        Assert.Empty(_written);
    }

    [Fact]
    public async Task Switching_to_allow_releases_the_pending_requests_and_the_drain_sends_their_writes()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        await ReplyAsync("4049159495");
        await _agent.CommentAsync("WI-1", "Rebased.", RunId);
        var requests = await Task.WhenAll(Queue.Select(RequestOfAsync));

        Permission(RemoteWorkItemPermissionState.Allow);
        var changer = WorkItemActor.Human("grace");
        await _requests.ReleasePendingPrWritesAsync("WI-1", changer, Ct);

        foreach (var request in requests)
        {
            var released = (await _store.GetAsync(request.Id, Ct))!;
            Assert.Equal((RequestStates.Approved, "grace"), (released.State, released.DecidedBy));
            Assert.Contains("switching PR comments to Allow", released.Outcome, StringComparison.Ordinal);
        }
        Assert.Empty(_written);

        await DrainAsync();

        Assert.Equal(2, _written.Count);
        Assert.Null(Row);
    }

    [Fact]
    public async Task Switching_to_allow_leaves_pending_a_write_held_because_its_actor_asks_first_and_one_from_before_the_reason_was_recorded()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var bySwitch = await ReplyAsync("4049159495");
        var askedFirst = await _agent.ReplyAsync("WI-1", "4051372317", "Asked first.", RunId, gate: PrWriteGate.AskFirst);
        Assert.True(askedFirst.Ok, askedFirst.Message);
        var older = await _store.CreateAsync(new Request
        {
            Kind = RequestKinds.PrComment, WorkItemId = "WI-1", TargetKey = $"prComment:{RunId}:older",
            Payload = new RequestPayloads.PrComment(RunId, "older", PrQueuedWrite.Comment, null, "From before.").ToJson(),
            RequesterKind = RequesterKinds.Run, RequesterId = RunId,
        }, Ct);
        var switchRequest = await RequestOfAsync(bySwitch);
        var askFirstRequest = await RequestOfAsync(askedFirst.Id);

        Permission(RemoteWorkItemPermissionState.Allow);
        await _requests.ReleasePendingPrWritesAsync("WI-1", WorkItemActor.Human("grace"), Ct);

        Assert.Equal(RequestStates.Approved, (await _store.GetAsync(switchRequest.Id, Ct))!.State);
        Assert.Equal(RequestStates.Pending, (await _store.GetAsync(askFirstRequest.Id, Ct))!.State);
        Assert.Equal(RequestStates.Pending, (await _store.GetAsync(older.Request!.Id, Ct))!.State);
    }

    [Fact]
    public async Task A_write_that_had_to_ask_first_keeps_that_reason_when_its_request_is_made_after_a_crash()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        var askedFirst = await _agent.ReplyAsync("WI-1", "4051372317", "Asked first.", RunId, gate: PrWriteGate.AskFirst);
        Assert.True(askedFirst.Ok, askedFirst.Message);
        Assert.Equal(RequestPayloads.PrCommentHeldBy.AskFirst, Assert.Single(Queue).HeldBy);

        // ILD stopped after the write was queued and before its request was made.
        var lost = new PrQueuedWrite("w1", PrQueuedWrite.Reply, "4049159495", "lost its request", null, null,
            DateTime.UtcNow.AddMinutes(-5), RequestId: PrQueuedWrite.RequestPending, AskingSince: DateTime.UtcNow.AddMinutes(-5),
            HeldBy: RequestPayloads.PrCommentHeldBy.AskFirst);
        await PrRunSeed.SetQueueAsync(_db, RunId, PrCommentQueueJson.Serialize([lost]));
        await _requests.HoldQueuedPrWritesAsync("WI-1", Ct);
        var request = await RequestOfAsync(Assert.Single(Queue));
        Assert.Equal(RequestPayloads.PrCommentHeldBy.AskFirst, RequestPayloads.PrComment.Read(request.Payload).HeldBy);

        Permission(RemoteWorkItemPermissionState.Allow);
        await _requests.ReleasePendingPrWritesAsync("WI-1", WorkItemActor.Human("grace"), Ct);
        await DrainAsync();

        Assert.Equal(RequestStates.Pending, (await _store.GetAsync(request.Id, Ct))!.State);
        Assert.Empty(_written);
    }

    [Fact]
    public async Task The_drain_asks_about_a_write_the_permission_change_has_not_reached_instead_of_sending_it()
    {
        // Queued under Allow; the permission is Ask by the time the node runs, but nothing has updated the queue yet.
        await ReplyAsync();
        Permission(RemoteWorkItemPermissionState.Ask);

        await DrainAsync();

        Assert.Empty(_written);
        var write = Assert.Single(Queue);
        Assert.Equal(RequestStates.Pending, (await RequestOfAsync(write)).State);
    }

    [Fact]
    public async Task The_drain_does_not_send_a_pending_write_just_because_the_permission_went_back_to_allow()
    {
        Permission(RemoteWorkItemPermissionState.Ask);
        await ReplyAsync();
        Permission(RemoteWorkItemPermissionState.Allow);

        await DrainAsync();

        // Released only by the change's own release (or an approval), at the next visit after that.
        Assert.Empty(_written);
        Assert.Single(Queue);
    }

    // ---- A grant's held write ----

    [Fact]
    public async Task A_grants_held_write_is_filed_under_that_grant_and_only_it_can_list_or_withdraw_it()
    {
        var grant = Guid.NewGuid();
        var other = Guid.NewGuid();

        var queued = await _agent.ReplyAsync("WI-1", "4049159495", "That compiles.", null, null, gate: PrWriteGate.AskFirst, callerGrantId: grant);

        Assert.True(queued.Ok, queued.Message);
        var write = Queue.Single();
        Assert.Equal(grant, write.QueuedByGrantId);
        Assert.Null(write.QueuedByRunId);
        var request = await RequestOfAsync(write);
        Assert.Equal((RequestKinds.PrComment, RequestStates.Pending, RequesterKinds.Grant, grant), (request.Kind, request.State, request.RequesterKind, request.RequesterId));

        Assert.Equal(write.Id, Assert.Single((await _agent.ListQueuedAsync("WI-1", null, null, grant)).Writes).Id);
        Assert.Empty((await _agent.ListQueuedAsync("WI-1", null, null, other)).Writes);
        Assert.Empty((await _agent.ListQueuedAsync("WI-1", RunId, null)).Writes);

        Assert.False((await _agent.WithdrawAsync("WI-1", write.Id, null, null, other)).Ok);
        Assert.Single(Queue);
        Assert.True((await _agent.WithdrawAsync("WI-1", write.Id, null, null, grant)).Ok);
        Assert.Null(Row);
        Assert.Equal(RequestStates.Withdrawn, (await _store.GetAsync(request.Id, Ct))!.State);
    }
}
