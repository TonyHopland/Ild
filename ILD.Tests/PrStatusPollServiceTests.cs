using ILD.Data;
using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using ILD.Tests.Fakes;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

public class PrStatusPollServiceTests
{
    private const string PrUrl = "https://github.com/team/repo/pull/7";

    private static RemotePrSnapshot Snapshot(
        string state = "open",
        bool merged = false,
        RemotePrCiStatus ci = RemotePrCiStatus.None,
        bool approved = false,
        bool changesRequested = false,
        IReadOnlyList<RemotePrCheck>? failedChecks = null,
        string? headSha = null)
        => new("t", "b", state, merged, null, null, ci,
            failedChecks ?? Array.Empty<RemotePrCheck>(), approved, changesRequested,
            Array.Empty<RemotePrConversationEntry>(), DateTime.UtcNow) { HeadSha = headSha };

    private static LoopNodeEdge CustomEdge(Guid sourceNodeId, string name) => new()
    {
        Id = Guid.NewGuid(),
        SourceNodeId = sourceNodeId,
        TargetNodeId = Guid.NewGuid(),
        EdgeType = EdgeType.Custom,
        Name = name,
    };

    private sealed class Harness : IDisposable
    {
        public LoopRun Run { get; }
        public LoopRunNode RunNode { get; }
        public TestDb Db { get; } = new();
        public Mock<ILoopRunStore> Runs { get; } = new();
        public Mock<IRemoteProvider> Remote { get; } = new();
        public Mock<ILoopEngine> Engine { get; } = new();
        public Mock<IRunNotifier> Notifier { get; } = new();
        public Mock<IWorkItemManager> WorkItems { get; } = new();
        public Mock<IEventLogService> EventLog { get; } = new();
        public Mock<IWorkItemNotifier> Board { get; } = new();
        public Mock<IProviderStore> Providers { get; } = new();
        public Mock<IRepositoryManager> Repositories { get; } = new();

        public Harness(RemotePrSnapshot snapshot, string? baseline, params LoopNodeEdge[] edges)
        {
            var loopNodeId = Guid.NewGuid();
            Run = new LoopRun
            {
                Id = Guid.NewGuid(),
                WorkItemId = "wi-1",
                PrUrl = PrUrl,
                Status = LoopRunStatus.WaitingHuman,
                CurrentNodeId = loopNodeId,
                PrPolledEdgeStates = baseline,
                RepositoryId = Guid.NewGuid(),
            };
            Providers.Setup(p => p.GetRepositoryByIdAsync(Run.RepositoryId.Value))
                .ReturnsAsync(new Repository { CloneUrl = "https://github.com/team/repo.git" });
            RunNode = new LoopRunNode
            {
                Id = Guid.NewGuid(),
                LoopRunId = Run.Id,
                LoopNodeId = loopNodeId,
                Status = LoopRunNodeStatus.WaitingHuman,
            };

            Runs.Setup(s => s.GetPrAwaitingMergeRunsAsync()).ReturnsAsync(new[] { Run });
            PrRunSeed.SeedParked(Db, Run.Id, loopNodeId);
            Runs.RecordPollsOn(new LoopRunStore(Db.Fresh()));
            Runs.Setup(s => s.GetRunNodeAsync(Run.Id, loopNodeId)).ReturnsAsync(RunNode);
            Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>())).ReturnsAsync(edges);
            Remote.Setup(r => r.GetPullRequestSnapshotAsync("https://github.com/team/repo", "7"))
                .ReturnsAsync(snapshot);
            ClaimsAgainst(Runs, Run);
        }

        public void Returns(RemotePrSnapshot snapshot)
            => Remote.Setup(r => r.GetPullRequestSnapshotAsync("https://github.com/team/repo", "7"))
                .ReturnsAsync(snapshot);

        public PrStatusPollService Build() => new(
            Runs.Object, Remote.Object, Engine.Object, Notifier.Object,
            NullLogger<PrStatusPollService>.Instance, new AgentTerminalHolds(), WorkItems.Object, EventLog.Object, Board.Object,
            providers: Providers.Object, repositories: Repositories.Object);

        public void Dispose() => Db.Dispose();
    }

    [Theory]
    [InlineData("open", false, "pinned", false)]
    [InlineData("open", false, "moved", true)]
    [InlineData("open", false, null, false)]
    [InlineData("closed", false, "pinned", true)]
    [InlineData("closed", true, "pinned", true)]
    public async Task A_pending_merge_request_goes_stale_when_the_pull_request_closes_merges_or_its_head_moves(
        string state, bool merged, string? head, bool stale)
    {
        using var h = new Harness(Snapshot(state: state, merged: merged, ci: RemotePrCiStatus.Pending, headSha: head), baseline: null);
        var requests = new RequestStore(h.Db.Context);
        var created = await requests.CreateAsync(new Request
        {
            Kind = RequestKinds.Merge, WorkItemId = h.Run.WorkItemId, TargetKey = "merge:wi-1", Payload = "{}", Snapshot = new RequestPayloads.MergeSnapshot("pinned").ToJson(),
            RequesterKind = RequesterKinds.Chat, RequesterId = Guid.NewGuid(),
        }, TestContext.Current.CancellationToken);
        var events = new RequestEvents(requests, h.Board.Object);

        await new PrStatusPollService(
            h.Runs.Object, h.Remote.Object, h.Engine.Object, h.Notifier.Object, NullLogger<PrStatusPollService>.Instance, new AgentTerminalHolds(),
            h.WorkItems.Object, h.EventLog.Object, h.Board.Object, requestEvents: events).PollOnceAsync(TestContext.Current.CancellationToken);

        var after = (await requests.GetAsync(created.Request!.Id, TestContext.Current.CancellationToken))!;
        Assert.Equal(stale ? RequestStates.Stale : RequestStates.Pending, after.State);
    }

    [Fact]
    public async Task A_moved_head_leaves_pr_comment_requests_pending()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Pending, headSha: "moved"), baseline: null);
        var requests = new RequestStore(h.Db.Context);
        var comment = await requests.CreateAsync(new Request
        {
            Kind = RequestKinds.PrComment, WorkItemId = h.Run.WorkItemId, TargetKey = $"prComment:{h.Run.Id}:w1",
            Payload = new RequestPayloads.PrComment(h.Run.Id, "w1", PrQueuedWrite.Reply, "4049159495", "That compiles.").ToJson(), Snapshot = null,
            RequesterKind = RequesterKinds.Run, RequesterId = h.Run.Id,
        }, TestContext.Current.CancellationToken);
        var merge = await requests.CreateAsync(new Request
        {
            Kind = RequestKinds.Merge, WorkItemId = h.Run.WorkItemId, TargetKey = "merge:wi-1", Payload = "{}",
            Snapshot = new RequestPayloads.MergeSnapshot("pinned").ToJson(), RequesterKind = RequesterKinds.Chat, RequesterId = Guid.NewGuid(),
        }, TestContext.Current.CancellationToken);

        await new PrStatusPollService(
            h.Runs.Object, h.Remote.Object, h.Engine.Object, h.Notifier.Object, NullLogger<PrStatusPollService>.Instance, new AgentTerminalHolds(),
            h.WorkItems.Object, h.EventLog.Object, h.Board.Object, requestEvents: new RequestEvents(requests, h.Board.Object)).PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(RequestStates.Pending, (await requests.GetAsync(comment.Request!.Id, TestContext.Current.CancellationToken))!.State);
        Assert.Equal(RequestStates.Stale, (await requests.GetAsync(merge.Request!.Id, TestContext.Current.CancellationToken))!.State);
    }

    [Fact]
    public async Task A_state_that_turns_up_while_the_agent_terminal_is_open_fires_once_it_closes()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Failed), baseline: null);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[] { CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnCiFailed) });
        var holds = new AgentTerminalHolds();
        PrStatusPollService Poller() => new(
            h.Runs.Object, h.Remote.Object, h.Engine.Object, h.Notifier.Object, NullLogger<PrStatusPollService>.Instance, holds: holds);
        var terminal = holds.TryOpen(h.Run.Id)!;

        await Poller().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);

        terminal.Dispose();
        await Poller().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnCiFailed), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task Persists_snapshot_and_pushes_gui_update_every_tick()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Pending), baseline: null);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Runs.Verify(s => s.TryRecordPrPollAsync(h.Run.Id, It.IsAny<Guid>(), It.Is<string?>(x => x != null), It.IsAny<string?>()), Times.Once);
        h.Notifier.Verify(n => n.PrSnapshotChangedAsync(h.Run.Id), Times.Once);
        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
    }

    [Theory]
    [InlineData(RemotePrCiStatus.Failed)]
    [InlineData(RemotePrCiStatus.Passed)]
    public async Task A_terminal_ci_moving_back_to_pending_is_stored_and_notifies_the_board_once(RemotePrCiStatus before)
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Pending), baseline: null);
        h.Run.PrSnapshot = PrSnapshotJson.Serialize(Snapshot(ci: before));
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(RemotePrCiStatus.Pending, PrSnapshotJson.TryParse(h.Run.PrSnapshot)!.Ci);
        h.Board.Verify(n => n.PrStatusChangedAsync("wi-1"), Times.Once);
    }

    [Fact]
    public async Task A_poll_that_still_reads_the_old_head_stores_nothing_and_fires_nothing()
    {
        // The push cleared the stored result; the forge still reports the old head with its red CI.
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Failed, headSha: "old"), baseline: null);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[] { CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnCiFailed) });
        h.Run.PrSnapshot = null;
        h.Run.PrPushedCommit = "pushed";
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Null(h.Run.PrSnapshot);
        Assert.Null(h.Run.PrPolledEdgeStates);
        h.Runs.Verify(s => s.TryRecordPrPollAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
        h.Runs.Verify(s => s.ClearPrPushedCommitAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        h.Notifier.Verify(n => n.PrSnapshotChangedAsync(It.IsAny<Guid>()), Times.Never);
        h.Board.Verify(n => n.PrStatusChangedAsync(It.IsAny<string>()), Times.Never);
        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task A_poll_that_reads_the_pushed_commit_stores_the_result_and_clears_the_record()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Pending, headSha: "pushed"), baseline: null);
        h.Run.PrSnapshot = null;
        h.Run.PrPushedCommit = "pushed";
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(RemotePrCiStatus.Pending, PrSnapshotJson.TryParse(h.Run.PrSnapshot)!.Ci);
        h.Runs.Verify(s => s.ClearPrPushedCommitAsync(h.Run.Id, "pushed"), Times.Once);
        h.Board.Verify(n => n.PrStatusChangedAsync("wi-1"), Times.Once);
    }

    [Fact]
    public async Task Someone_elses_push_after_ILDs_ends_the_wait()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Failed, headSha: "theirs"), baseline: null);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[] { CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnCiFailed) });
        h.Repositories.Setup(r => r.IsAncestorAsync("https://github.com/team/repo.git", "theirs", "pushed", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        h.Run.PrPushedCommit = "pushed";

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Runs.Verify(s => s.ClearPrPushedCommitAsync(h.Run.Id, "pushed"), Times.Once);
        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnCiFailed), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task A_merge_read_with_the_old_head_is_recorded_without_the_old_commits_CI()
    {
        using var h = new Harness(Snapshot(state: "closed", merged: true, ci: RemotePrCiStatus.Failed, headSha: "old"), baseline: null);
        h.Repositories.Setup(r => r.IsAncestorAsync(It.IsAny<string>(), "old", "pushed", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        h.Run.PrPushedCommit = "pushed";

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(RemotePrCiStatus.None, PrSnapshotJson.TryParse(h.Run.PrSnapshot)!.Ci);
        h.Runs.Verify(s => s.ClearPrPushedCommitAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        h.WorkItems.Verify(w => w.RecordMergeAsync("wi-1", h.Run.Id, PrUrl, null, It.IsAny<DateTime?>()), Times.Once);
    }

    [Fact]
    public async Task A_state_whose_signal_was_interrupted_is_sent_again_on_the_next_poll()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Failed), baseline: null);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[] { CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnCiFailed) });
        h.Engine.SetupSequence(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id, It.IsAny<NodeSignal>(), It.IsAny<bool>()))
            .ThrowsAsync(new InvalidOperationException("interrupted"))
            .Returns(Task.CompletedTask);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnCiFailed), It.IsAny<bool>()), Times.Exactly(2));
    }

    [Fact]
    public async Task A_run_with_no_recorded_commit_is_polled_whatever_head_the_forge_reports()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Pending, headSha: "anything"), baseline: null);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(h.Run.PrSnapshot);
        h.Runs.Verify(s => s.ClearPrPushedCommitAsync(It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task An_unchanged_badge_does_not_notify_the_board()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Pending), baseline: null);
        h.Run.PrSnapshot = PrSnapshotJson.Serialize(Snapshot(ci: RemotePrCiStatus.Pending));
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Board.Verify(n => n.PrStatusChangedAsync(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task The_first_snapshot_after_a_clear_notifies_the_board()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Pending), baseline: null);
        h.Run.PrSnapshot = null;
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Board.Verify(n => n.PrStatusChangedAsync("wi-1"), Times.Once);
    }

    [Fact]
    public async Task Persisted_snapshot_serializes_ci_as_string_name_not_ordinal()
    {
        // The frontend declares `ci` as a string union and indexes CI_LABELS[ci];
        // a numeric enum ("ci":2) would render a blank CI badge. The persisted
        // blob is round-tripped verbatim into the API response, so it must carry
        // the enum's string name.
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Passed), baseline: null);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(h.Run.PrSnapshot);
        Assert.Contains("\"ci\":\"Passed\"", h.Run.PrSnapshot);
        Assert.DoesNotContain("\"ci\":2", h.Run.PrSnapshot!);
    }

    [Fact]
    public async Task Fires_connected_edge_on_newly_true_state()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Failed), baseline: null);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[] { CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnCiFailed) });

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnCiFailed), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public void A_snapshot_persisted_before_draft_and_merge_blocked_existed_still_reads_back()
    {
        const string legacy = """
            {"title":"t","body":"b","state":"open","merged":false,"mergeable":true,"mergeableState":"clean",
             "ci":"Passed","failedChecks":[],"approved":false,"changesRequested":false,"conversation":[],
             "fetchedAt":"2026-09-01T00:00:00Z"}
            """;

        var parsed = PrSnapshotJson.TryParse(legacy);

        Assert.NotNull(parsed);
        Assert.Equal(RemotePrCiStatus.Passed, parsed!.Ci);
        Assert.False(parsed.Draft);
        Assert.False(parsed.MergeBlocked);
    }

    [Fact]
    public async Task Ci_failed_signal_carries_the_failing_checks_as_the_node_output()
    {
        // The signal's output becomes the resumed PR node's output — i.e. the
        // next node's {{Node.Input}}. Empty, the fix-it agent can only
        // guess why CI went red.
        using var h = new Harness(Snapshot(
            ci: RemotePrCiStatus.Failed,
            failedChecks: new[] { new RemotePrCheck("build", "failure", "https://ci/build", "tsc: 3 errors", "991") }),
            baseline: null);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[] { CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnCiFailed) });

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnCiFailed
                && sig.Output != null
                && sig.Output.Contains("build")
                && sig.Output.Contains("https://ci/build")
                && sig.Output.Contains("tsc: 3 errors")
                // …and the way to the log behind the summary, addressed to this run's work item.
                && sig.Output.Contains("check id: 991")
                && sig.Output.Contains("get_ci_log")
                && sig.Output.Contains("wi-1")), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task Every_fired_edge_carries_a_reason_not_an_empty_output()
    {
        using var h = new Harness(Snapshot(state: "closed", merged: true), baseline: null);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[] { CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnMerged) });

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => !string.IsNullOrWhiteSpace(sig.Output)), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task A_poll_after_the_merge_button_recorded_on_merged_does_not_fire_it_again()
    {
        // The merge button fires on_merged and writes the state into the baseline;
        // the next tick reading the same merged pull request finds nothing new.
        using var h = new Harness(Snapshot(state: "closed", merged: true), baseline: LoopOutputs.OnMerged);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[] { CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnMerged) });

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task Does_not_fire_when_edge_unconnected_but_still_persists()
    {
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Failed), baseline: null);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Runs.Verify(s => s.TryRecordPrPollAsync(h.Run.Id, It.IsAny<Guid>(), It.IsAny<string?>(), It.Is<string?>(x => x!.Contains(LoopOutputs.OnCiFailed))), Times.Once);
        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
    }

    [Fact]
    public async Task Fires_highest_priority_among_connected_newly_true()
    {
        // Both changes-requested and CI-failed newly true and connected; the
        // higher-priority on_rejected wins.
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Failed, changesRequested: true), baseline: null);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[]
            {
                CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnCiFailed),
                CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnRejected),
            });

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnRejected), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task Does_not_refire_a_state_already_in_the_baseline()
    {
        // CI was already failing last tick (in the baseline), so it is not a
        // transition this tick and must not fire again.
        using var h = new Harness(Snapshot(ci: RemotePrCiStatus.Failed), baseline: LoopOutputs.OnCiFailed);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(new[] { CustomEdge(h.RunNode.LoopNodeId, LoopOutputs.OnCiFailed) });

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
    }

    // ── ILD merges on Allow ───────────────────────────────────────────────

    private const string RepoUrl = "https://github.com/team/repo";

    /// <summary>A pull request ILD may merge: open, green, mergeable, not a draft, not blocked.</summary>
    private static RemotePrSnapshot Green(bool approved = false)
        => new RemotePrSnapshot("t", "b", "open", false, true, "clean", RemotePrCiStatus.Passed,
            Array.Empty<RemotePrCheck>(), approved, false,
            Array.Empty<RemotePrConversationEntry>(), DateTime.UtcNow) with { Draft = false, MergeBlocked = false, HeadSha = "head-1" };

    private static RemotePrSnapshot MergedByHand()
        => Snapshot(state: "closed", merged: true);

    /// <summary>
    /// The store's compare-and-set, kept on the run instance the poller is handed:
    /// a write lands only when the run still holds what the caller expected.
    /// </summary>
    private static void ClaimsAgainst(Mock<ILoopRunStore> runs, LoopRun run)
        => runs.Setup(s => s.TrySetPrAutoMergeAsync(run.Id, It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync((Guid _, PrAutoMerge? expected, PrAutoMerge? next, string? error, string? attemptHead) =>
            {
                if (run.PrAutoMerge != expected)
                    return false;
                run.PrAutoMerge = next;
                run.PrAutoMergeError = error;
                if (attemptHead is not null)
                    run.PrMergeAttemptHead = attemptHead;
                return true;
            });

    private static Harness AutoMergeHarness(RemotePrSnapshot snapshot, PrAutoMerge? state, params string[] wired)
    {
        var h = new Harness(snapshot, baseline: null);
        h.Runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
            .ReturnsAsync(wired.Select(name => CustomEdge(h.RunNode.LoopNodeId, name)).ToArray());
        h.Run.PrAutoMerge = state;
        h.Run.HumanFeedbackReason = HumanFeedbackReasons.PrAwaitingMerge;
        h.WorkItems.Setup(m => m.IsMergeAllowedAsync("wi-1")).ReturnsAsync(true);
        h.WorkItems.Setup(m => m.GetWorkItemAsync("wi-1")).ReturnsAsync(new WorkItemView
        {
            Id = "wi-1",
            Title = "T",
            Permissions = new RemoteWorkItemPermissions { Merge = RemoteWorkItemPermissionState.Allow },
            BranchName = "ild/wi-1-feature",
        });
        return h;
    }

    private static void VerifyMergeCalls(Harness h, Times times)
        => h.Remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()), times);

    [Fact]
    public async Task Merge_on_Allow_merges_once_on_the_first_green_tick_before_any_edge_and_on_merged_fires_next_tick()
    {
        // on_ci_passed and on_approved are wired and both go true on the very
        // tick the merge becomes possible: neither may take the run off the PR
        // node before ILD has merged.
        using var h = AutoMergeHarness(Green(approved: true), null,
            LoopOutputs.OnCiPassed, LoopOutputs.OnApproved, LoopOutputs.OnMerged);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>())).ReturnsAsync(true);
        h.Remote.Setup(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>()), Times.Once);
        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
        Assert.Equal(PrAutoMerge.IldMerged, h.Run.PrAutoMerge);
        // The tick still records what it saw, all of it as seen, and the merge as a merge.
        h.Runs.Verify(s => s.TryRecordPrPollAsync(h.Run.Id, It.IsAny<Guid>(), It.Is<string?>(x => x != null),
            It.Is<string?>(x => PrNodeEdges.ParseStates(x).Contains(LoopOutputs.OnCiPassed))), Times.Once);
        h.WorkItems.Verify(w => w.RecordMergeAsync("wi-1", h.Run.Id, PrUrl, null, It.IsAny<DateTime?>()), Times.Once);
        h.EventLog.Verify(e => e.AppendAsync(h.Run.Id, EventType.PrMerged, It.IsAny<string>(),
            It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Once);
        // The same branch the manual merge would delete.
        h.Remote.Verify(r => r.DeleteBranchAsync(It.IsAny<string>(), "ild/wi-1-feature"), Times.Once);
        // Read, merged and tidied up: nothing else was asked of the provider, its own auto-merge least of all.
        h.Remote.Verify(r => r.GetPullRequestSnapshotAsync(It.IsAny<string>(), "7"), Times.Once);
        h.Remote.VerifyNoOtherCalls();

        h.Returns(MergedByHand());
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnMerged), It.IsAny<bool>()), Times.Once);
        VerifyMergeCalls(h, Times.Once());
        Assert.Equal(LoopRunStatus.WaitingHuman, h.Run.Status);
    }

    [Fact]
    public async Task A_switch_to_Ask_after_the_first_read_stops_the_merge_and_puts_the_claim_back()
    {
        using var h = AutoMergeHarness(Green(), null, LoopOutputs.OnCiPassed);
        // The first read lets it claim; the read after the claim says Ask.
        h.WorkItems.SetupSequence(m => m.IsMergeAllowedAsync("wi-1")).ReturnsAsync(true).ReturnsAsync(false);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
        Assert.Null(h.Run.PrAutoMerge);
        h.Runs.Verify(s => s.TrySetPrAutoMergeAsync(h.Run.Id, null, PrAutoMerge.IldMerging, null, It.IsAny<string?>()), Times.Once);

        // Allow again: the next tick merges, with nothing to arm first.
        h.WorkItems.Setup(m => m.IsMergeAllowedAsync("wi-1")).ReturnsAsync(true);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1")).ReturnsAsync(true);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        VerifyMergeCalls(h, Times.Once());
    }

    [Fact]
    public async Task A_permission_that_cannot_be_read_after_the_claim_merges_nothing_and_is_tried_again()
    {
        using var h = AutoMergeHarness(Green(), null);
        h.WorkItems.SetupSequence(m => m.IsMergeAllowedAsync("wi-1"))
            .ReturnsAsync(true).ThrowsAsync(new HttpRequestException("work item server down")).ReturnsAsync(true).ReturnsAsync(true);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1")).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        VerifyMergeCalls(h, Times.Never());
        Assert.Null(h.Run.PrAutoMerge);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        VerifyMergeCalls(h, Times.Once());
        Assert.Equal(PrAutoMerge.IldMerged, h.Run.PrAutoMerge);
    }

    [Fact]
    public async Task A_fault_while_reading_the_permission_after_the_claim_gives_the_claim_back_and_is_not_taken_for_an_outage()
    {
        using var h = AutoMergeHarness(Green(), null);
        var logger = new Mock<Microsoft.Extensions.Logging.ILogger<PrStatusPollService>>();
        h.WorkItems.SetupSequence(m => m.IsMergeAllowedAsync("wi-1")).ReturnsAsync(true).ThrowsAsync(new NullReferenceException("a bug"));

        await new PrStatusPollService(h.Runs.Object, h.Remote.Object, h.Engine.Object, h.Notifier.Object, logger.Object, new AgentTerminalHolds(),
            h.WorkItems.Object, h.EventLog.Object, h.Board.Object).PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
        Assert.Null(h.Run.PrAutoMerge);
        // It reaches the pass's own handler, which reports the run's poll as failed, carrying the fault itself.
        logger.Verify(l => l.Log(Microsoft.Extensions.Logging.LogLevel.Warning, It.IsAny<Microsoft.Extensions.Logging.EventId>(),
            It.Is<It.IsAnyType>((v, _) => $"{v}".StartsWith("PR heartbeat failed", StringComparison.Ordinal)),
            It.IsAny<NullReferenceException>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task A_pull_request_without_CI_is_never_merged_and_never_tried()
    {
        using var h = AutoMergeHarness(Green() with { Ci = RemotePrCiStatus.None }, null);

        for (var tick = 0; tick < 3; tick++)
            await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
        Assert.Null(h.Run.PrAutoMerge);
        h.Runs.Verify(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge?>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task A_failed_merge_is_never_repeated_on_its_head_and_each_new_head_gets_one_attempt()
    {
        using var h = AutoMergeHarness(Green(), null);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1")).ReturnsAsync(false);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-2")).ReturnsAsync(false);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-3")).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal((PrAutoMerge.IldFailed, "head-1"), (h.Run.PrAutoMerge, h.Run.PrMergeAttemptHead));

        h.Returns(Green() with { HeadSha = "head-2" });
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        Assert.Equal((PrAutoMerge.IldFailed, "head-2"), (h.Run.PrAutoMerge, h.Run.PrMergeAttemptHead));

        h.Returns(Green() with { HeadSha = "head-3" });
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PrAutoMerge.IldMerged, h.Run.PrAutoMerge);
        foreach (var head in new[] { "head-1", "head-2", "head-3" })
            h.Remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", head), Times.Once);
        VerifyMergeCalls(h, Times.Exactly(3));
    }

    [Fact]
    public async Task A_failure_recorded_without_its_head_is_taken_as_the_current_head_and_only_a_later_head_is_tried()
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldFailed);
        h.Run.PrAutoMergeError = "refused";
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>())).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
        Assert.Equal((PrAutoMerge.IldFailed, "refused", "head-1"), (h.Run.PrAutoMerge, h.Run.PrAutoMergeError, h.Run.PrMergeAttemptHead));

        h.Returns(Green() with { HeadSha = "head-2" });
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-2"), Times.Once);
        Assert.Equal(PrAutoMerge.IldMerged, h.Run.PrAutoMerge);
    }

    [Fact]
    public async Task Ask_after_the_claim_on_a_new_head_leaves_that_head_untried()
    {
        using var h = AutoMergeHarness(Green() with { HeadSha = "head-2" }, PrAutoMerge.IldFailed);
        h.Run.PrMergeAttemptHead = "head-1";
        h.Run.PrAutoMergeError = "refused";
        // The first read lets it claim; the read after the claim says Ask.
        h.WorkItems.SetupSequence(m => m.IsMergeAllowedAsync("wi-1")).ReturnsAsync(true).ReturnsAsync(false);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-2")).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
        Assert.Equal((null, null), (h.Run.PrAutoMerge, h.Run.PrAutoMergeError));

        h.WorkItems.Setup(m => m.IsMergeAllowedAsync("wi-1")).ReturnsAsync(true);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Once());
        Assert.Equal(PrAutoMerge.IldMerged, h.Run.PrAutoMerge);
    }

    [Fact]
    public async Task A_merge_the_provider_refuses_in_its_own_words_shows_them_to_the_person()
    {
        using var h = AutoMergeHarness(Green(), null);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1"))
            .ThrowsAsync(new RemoteMergeRefusedException("At least 1 approving review is required by reviewers with write access."));

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PrAutoMerge.IldFailed, h.Run.PrAutoMerge);
        Assert.Equal("the provider refused the merge: At least 1 approving review is required by reviewers with write access.", h.Run.PrAutoMergeError);
        h.EventLog.Verify(e => e.AppendAsync(h.Run.Id, EventType.PrMergeFailed, It.Is<string>(m => m.Contains("At least 1 approving review is required")),
            It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task A_repository_that_requires_the_merge_queue_is_left_to_a_person_who_is_told_why()
    {
        using var h = AutoMergeHarness(Green(), null);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1"))
            .ThrowsAsync(new RemoteMergeQueueRequiredException("Changes must be made through the merge queue"));

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Once());
        Assert.Equal((PrAutoMerge.IldFailed, RemoteMergeQueueRequiredException.ForPerson), (h.Run.PrAutoMerge, h.Run.PrAutoMergeError));
        h.EventLog.Verify(e => e.AppendAsync(h.Run.Id, EventType.PrMergeFailed, It.Is<string>(m => m.Contains("merge queue")),
            It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Once);
    }

    [Theory]
    [InlineData(PrAutoMerge.Native)]
    [InlineData(PrAutoMerge.IldPendingUnconfirmed)]
    [InlineData(PrAutoMerge.Disarming)]
    [InlineData(PrAutoMerge.IldMerged)]
    [InlineData(PrAutoMerge.IldFailed)]
    public async Task AutoMerge_never_merges_a_run_that_was_tried_or_whose_provider_may_still_merge_it(PrAutoMerge? state)
    {
        // The first three: an earlier version turned the provider's auto-merge on, and it is not yet cancelled.
        using var h = AutoMergeHarness(Green(), state, LoopOutputs.OnCiPassed);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>())).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
        Assert.Equal(state, h.Run.PrAutoMerge);
    }

    [Theory]
    [InlineData("ci pending")]
    [InlineData("ci failed")]
    [InlineData("no checks")]
    [InlineData("draft")]
    [InlineData("conflicts")]
    [InlineData("dirty")]
    [InlineData("mergeability unknown")]
    [InlineData("blocked")]
    [InlineData("changes requested")]
    [InlineData("no head commit")]
    public async Task AutoMerge_waits_on_a_pull_request_it_may_not_merge_yet_and_merges_once_it_may(string why)
    {
        var green = Green();
        var notYet = why switch
        {
            "ci pending" => green with { Ci = RemotePrCiStatus.Pending },
            "ci failed" => green with { Ci = RemotePrCiStatus.Failed },
            "no checks" => green with { Ci = RemotePrCiStatus.None },
            "draft" => green with { Draft = true },
            "conflicts" => green with { Mergeable = false },
            "dirty" => green with { MergeableState = "dirty" },
            "mergeability unknown" => green with { Mergeable = null },
            // A missing required review or branch protection, as GitHub and Azure DevOps report it.
            "blocked" => green with { MergeBlocked = true },
            "changes requested" => green with { ChangesRequested = true },
            "no head commit" => green with { HeadSha = null },
            _ => throw new ArgumentOutOfRangeException(nameof(why)),
        };
        using var h = AutoMergeHarness(notYet, null);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>())).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
        // Waiting spends nothing: the one attempt is still to come.
        Assert.Null(h.Run.PrAutoMerge);

        h.Returns(green);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>()), Times.Once);
    }

    [Theory]
    [InlineData("permission is Ask")]
    [InlineData("work item gone")]
    [InlineData("work item unreadable")]
    public async Task AutoMerge_reads_the_permission_live_and_makes_no_attempt_without_it(string why)
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldPending);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>())).ReturnsAsync(true);
        switch (why)
        {
            case "permission is Ask":
                // The tag alone is nothing: the permission decides, and is read without loading the item.
                h.WorkItems.Setup(m => m.IsMergeAllowedAsync("wi-1")).ReturnsAsync(false);
                break;
            case "work item gone":
                h.WorkItems.Setup(m => m.GetWorkItemAsync("wi-1")).ReturnsAsync((WorkItemView?)null);
                break;
            default:
                h.WorkItems.Setup(m => m.GetWorkItemAsync("wi-1")).ThrowsAsync(new HttpRequestException("work item server down"));
                break;
        }

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
        Assert.Equal(PrAutoMerge.IldPending, h.Run.PrAutoMerge);
        // The rest of the tick is untouched.
        h.Runs.Verify(s => s.TryRecordPrPollAsync(h.Run.Id, It.IsAny<Guid>(), It.Is<string?>(x => x != null), It.IsAny<string?>()), Times.Once);

        if (why == "permission is Ask")
        {
            h.WorkItems.Verify(m => m.GetWorkItemAsync(It.IsAny<string>()), Times.Never());
            return;
        }
        // Nothing was attempted, so a later tick that can read the item still merges.
        h.WorkItems.Setup(m => m.GetWorkItemAsync("wi-1"))
            .ReturnsAsync(new WorkItemView { Id = "wi-1", Title = "T", Permissions = new RemoteWorkItemPermissions { Merge = RemoteWorkItemPermissionState.Allow } });
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        h.Remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task AutoMerge_does_not_merge_when_another_writer_holds_the_claim()
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldPending);
        h.Runs.Setup(s => s.TrySetPrAutoMergeAsync(h.Run.Id, It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge?>(), It.IsAny<string?>(), It.IsAny<string?>()))
            .ReturnsAsync(false);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>())).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_AutoMerge_leaves_the_run_parked_asks_a_human_and_is_never_retried_on_its_head(bool throws)
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldPending,
            LoopOutputs.OnCiFailed, LoopOutputs.OnMerged);
        var merge = h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>()));
        if (throws)
            merge.ThrowsAsync(new HttpRequestException("At least 1 approving review is required"));
        else
            merge.ReturnsAsync(false);
        var nodeId = h.Run.CurrentNodeId;
        var failedWhenPushed = false;
        h.Notifier.Setup(n => n.PrSnapshotChangedAsync(h.Run.Id))
            .Callback(() => failedWhenPushed |= h.Run.PrAutoMerge == PrAutoMerge.IldFailed)
            .Returns(Task.CompletedTask);
        string? logged = null;
        h.EventLog.Setup(e => e.AppendAsync(h.Run.Id, EventType.PrMergeFailed, It.IsAny<string>(),
                It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .Callback((Guid _, EventType _, string message, Guid? _, Guid? _, string? _) => logged = message)
            .ReturnsAsync(1L);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PrAutoMerge.IldFailed, h.Run.PrAutoMerge);
        Assert.False(string.IsNullOrWhiteSpace(h.Run.PrAutoMergeError));
        if (throws)
            Assert.Contains("At least 1 approving review is required", h.Run.PrAutoMergeError);
        // Still parked where it was, waiting on the merge.
        Assert.Equal(LoopRunStatus.WaitingHuman, h.Run.Status);
        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, h.Run.HumanFeedbackReason);
        Assert.Equal(nodeId, h.Run.CurrentNodeId);
        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
        // No escalation of any kind: nothing else reached the engine.
        h.Engine.VerifyNoOtherCalls();
        // A human is asked, in the log and in the UI.
        Assert.NotNull(logged);
        Assert.Contains($"Merge permission: ILD could not merge this PR ({h.Run.PrAutoMergeError}). Please merge it manually.", logged);
        Assert.True(failedWhenPushed);

        // Green again next tick, and on a fresh service: no second attempt.
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        VerifyMergeCalls(h, Times.Once());

        // The poller goes on handling the run: CI going red still routes.
        h.Returns(Green() with { Ci = RemotePrCiStatus.Failed });
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnCiFailed), It.IsAny<bool>()), Times.Once);

        // …and when the human merges by hand, the loop continues.
        h.Returns(MergedByHand());
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnMerged), It.IsAny<bool>()), Times.Once);
        VerifyMergeCalls(h, Times.Once());
    }

    [Fact]
    public async Task AutoMerge_names_the_commit_whose_CI_it_checked()
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldPending);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1")).ReturnsAsync(true);
        h.Remote.Setup(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1"), Times.Once);
        Assert.Equal(PrAutoMerge.IldMerged, h.Run.PrAutoMerge);
    }

    [Fact]
    public async Task A_merge_refused_because_the_head_moved_goes_back_to_pending_and_asks_no_one()
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldPending);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1"))
            .ThrowsAsync(new RemoteHeadMovedException("head-1", "head-2"));

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PrAutoMerge.IldPending, h.Run.PrAutoMerge);
        Assert.Null(h.Run.PrAutoMergeError);
        h.EventLog.Verify(e => e.AppendAsync(It.IsAny<Guid>(), EventType.PrMergeFailed, It.IsAny<string>(),
            It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Never);

        // The next tick looks again, against the new head's CI.
        h.Returns(Green() with { HeadSha = "head-2" });
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-2")).ReturnsAsync(true);
        h.Remote.Setup(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PrAutoMerge.IldMerged, h.Run.PrAutoMerge);
    }

    [Fact]
    public async Task A_head_that_moved_under_the_merge_ends_the_tick_without_firing_the_old_commits_edges()
    {
        using var h = AutoMergeHarness(Green(approved: true), PrAutoMerge.IldPending, LoopOutputs.OnCiPassed, LoopOutputs.OnApproved);
        var before = PrSnapshotJson.Serialize(Green() with { Ci = RemotePrCiStatus.Pending, HeadSha = "head-1" });
        h.Run.PrSnapshot = before;
        h.Run.PrPolledEdgeStates = "";
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1"))
            .ThrowsAsync(new RemoteHeadMovedException("head-1", "head-2"));

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
        Assert.Equal(PrAutoMerge.IldPending, h.Run.PrAutoMerge);
        // The old commit's green CI is not left on the card, and its states are not the baseline.
        Assert.Null(h.Run.PrSnapshot);
        Assert.Equal("", h.Run.PrPolledEdgeStates);

        // The next tick, on the new head, behaves normally: it merges.
        h.Returns(Green(approved: true) with { HeadSha = "head-2" });
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-2")).ReturnsAsync(true);
        h.Remote.Setup(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(true);
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PrAutoMerge.IldMerged, h.Run.PrAutoMerge);
        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
        Assert.NotNull(h.Run.PrSnapshot);
    }

    [Fact]
    public async Task After_a_moved_head_the_new_heads_green_CI_still_fires_on_ci_passed_if_it_cannot_be_merged()
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldPending, LoopOutputs.OnCiPassed);
        h.Run.PrPolledEdgeStates = "";
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", "head-1"))
            .ThrowsAsync(new RemoteHeadMovedException("head-1", "head-2"));
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        // The new head is green but no longer mergeable; the edge is still newly true for it.
        h.Returns(Green() with { HeadSha = "head-2", MergeBlocked = true });
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(s => s.EdgeName == LoopOutputs.OnCiPassed), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task A_snapshot_without_a_head_commit_makes_no_merge_attempt()
    {
        using var h = AutoMergeHarness(Green() with { HeadSha = null }, PrAutoMerge.IldPending);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        VerifyMergeCalls(h, Times.Never());
        Assert.Equal(PrAutoMerge.IldPending, h.Run.PrAutoMerge);
    }

    [Fact]
    public async Task A_failed_AutoMerge_tick_still_routes_the_edges_it_would_have_routed_even_when_the_log_is_down()
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldPending, LoopOutputs.OnCiPassed);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>())).ReturnsAsync(false);
        h.EventLog.Setup(e => e.AppendAsync(It.IsAny<Guid>(), It.IsAny<EventType>(), It.IsAny<string>(),
                It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()))
            .ThrowsAsync(new InvalidOperationException("event log unavailable"));

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PrAutoMerge.IldFailed, h.Run.PrAutoMerge);
        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnCiPassed), It.IsAny<bool>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_branch_that_will_not_delete_after_an_AutoMerge_is_reported_and_blocks_nothing(bool throws)
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldPending, LoopOutputs.OnCiPassed, LoopOutputs.OnMerged);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>())).ReturnsAsync(true);
        var delete = h.Remote.Setup(r => r.DeleteBranchAsync(It.IsAny<string>(), It.IsAny<string>()));
        if (throws)
            delete.ThrowsAsync(new HttpRequestException("forge down"));
        else
            delete.ReturnsAsync(false);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PrAutoMerge.IldMerged, h.Run.PrAutoMerge);
        h.Engine.Verify(e => e.SignalNodeResultAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<NodeSignal>(), It.IsAny<bool>()), Times.Never);
        if (!throws)
            h.EventLog.Verify(e => e.AppendAsync(h.Run.Id, EventType.BranchDeleteFailed, It.IsAny<string>(),
                It.IsAny<Guid?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Once);

        h.Returns(MergedByHand());
        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);
        h.Engine.Verify(e => e.SignalNodeResultAsync(h.Run.Id, h.RunNode.Id,
            It.Is<NodeSignal>(sig => sig.EdgeName == LoopOutputs.OnMerged), It.IsAny<bool>()), Times.Once);
    }

    [Fact]
    public async Task A_merge_that_throws_on_one_run_does_not_stop_the_next_run_merging()
    {
        using var h = AutoMergeHarness(Green(), PrAutoMerge.IldPending);
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "7", It.IsAny<string?>()))
            .ThrowsAsync(new TaskCanceledException("forge timed out"));

        var otherNodeId = Guid.NewGuid();
        var other = new LoopRun
        {
            Id = Guid.NewGuid(),
            WorkItemId = "wi-2",
            PrUrl = "https://github.com/team/other/pull/9",
            Status = LoopRunStatus.WaitingHuman,
            HumanFeedbackReason = HumanFeedbackReasons.PrAwaitingMerge,
            CurrentNodeId = otherNodeId,
            PrAutoMerge = PrAutoMerge.IldPending,
        };
        h.Runs.Setup(s => s.GetPrAwaitingMergeRunsAsync()).ReturnsAsync(new[] { h.Run, other });
        PrRunSeed.SeedParked(h.Db, other.Id, otherNodeId, "wi-2", other.PrUrl);
        h.Runs.Setup(s => s.GetRunNodeAsync(other.Id, otherNodeId)).ReturnsAsync(new LoopRunNode
        {
            Id = Guid.NewGuid(), LoopRunId = other.Id, LoopNodeId = otherNodeId, Status = LoopRunNodeStatus.WaitingHuman,
        });
        ClaimsAgainst(h.Runs, other);
        h.Remote.Setup(r => r.GetPullRequestSnapshotAsync("https://github.com/team/other", "9")).ReturnsAsync(Green());
        h.Remote.Setup(r => r.MergePullRequestAsync(It.IsAny<string>(), "9", It.IsAny<string?>())).ReturnsAsync(true);
        h.WorkItems.Setup(m => m.GetWorkItemAsync("wi-2"))
            .ReturnsAsync(new WorkItemView { Id = "wi-2", Title = "T2", Permissions = new RemoteWorkItemPermissions { Merge = RemoteWorkItemPermissionState.Allow } });
        h.WorkItems.Setup(m => m.IsMergeAllowedAsync("wi-2")).ReturnsAsync(true);

        await h.Build().PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(PrAutoMerge.IldFailed, h.Run.PrAutoMerge);
        Assert.Contains("forge timed out", h.Run.PrAutoMergeError);
        h.Remote.Verify(r => r.MergePullRequestAsync(It.IsAny<string>(), "9", It.IsAny<string?>()), Times.Once);
        Assert.Equal(PrAutoMerge.IldMerged, other.PrAutoMerge);
    }
}
