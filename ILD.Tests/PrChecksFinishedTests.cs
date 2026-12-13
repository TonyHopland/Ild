using ILD.Data;
using ILD.Core.Services.Implementations.Executors;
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
using Microsoft.EntityFrameworkCore;
using Moq;

namespace ILD.Tests;

/// <summary>
/// A chat following a work item hears once when CI on its parked pull request reaches a final result, unless an edge
/// takes the run off the node, which wakes the chat through the run.
/// </summary>
public class PrChecksFinishedTests
{
    private const string PrUrl = "https://github.com/team/repo/pull/7";
    private const string RepoUrl = "https://github.com/team/repo";

    private static readonly RemotePrCheck Failing = new("build", "failure", "https://ci/1", "boom", "42");

    /// <summary>What the adapter reports for a merge blocked by a required review or policy.</summary>
    private static RemotePrSnapshot BlockedShape(RemotePrSnapshot s) => s with { MergeableState = "blocked", MergeBlocked = true };

    /// <summary>What the adapter reports while the provider is still working out mergeability.</summary>
    private static readonly Func<RemotePrSnapshot, RemotePrSnapshot> UnknownShape = s => s with { Mergeable = null, MergeableState = "unknown", MergeBlocked = true };

    private static RemotePrSnapshot Snapshot(RemotePrCiStatus ci, string head, params RemotePrCheck[] failed)
        => new("t", "b", "open", false, null, null, ci, failed, false, false,
            Array.Empty<RemotePrConversationEntry>(), DateTime.UtcNow) { HeadSha = head, Mergeable = true, MergeableState = "clean" };

    private sealed class RecordingFeed : IWorkItemChangeFeed
    {
        public List<WorkItemChange> Published { get; } = new();
        public long Version => 0;
        public void Pulse() { }
        public Task PublishAsync(WorkItemChange change) { Published.Add(change); return Task.CompletedTask; }
        public IDisposable Subscribe(Func<WorkItemChange, Task> handler) => throw new NotSupportedException();
        public Task WaitAsync(long seen, TimeSpan timeout, CancellationToken ct) => throw new NotSupportedException();
        public IDisposable? TryOpenWait(string owner, int limit) => throw new NotSupportedException();
        public int OpenWaits(string owner) => 0;
    }

    private sealed class Harness : IDisposable
    {
        private readonly TestDb _db = new();
        private readonly Mock<IRemoteProvider> _remote = new();
        private readonly Mock<ILoopEngine> _engine = new();
        private readonly Mock<IWorkItemManager> _workItems = new();
        private readonly Mock<ILoopRunStore> _runs;
        private readonly LoopRun _run;
        public RecordingFeed Feed { get; } = new();
        public List<NodeSignal> Fired { get; } = new();

        public Harness(bool autoMerge = false, params string[] wiredEdges)
        {
            var loopNodeId = Guid.NewGuid();
            var seeded = PrRunSeed.SeedParked(_db, Guid.NewGuid(), loopNodeId);
            _run = new LoopRun
            {
                Id = seeded.Id,
                WorkItemId = "wi-1",
                PrUrl = PrUrl,
                Status = LoopRunStatus.WaitingHuman,
                HumanFeedbackReason = HumanFeedbackReasons.PrAwaitingMerge,
                CurrentNodeId = loopNodeId,
                PrAutoMerge = autoMerge ? PrAutoMerge.IldPending : PrAutoMerge.Native,
            };
            if (autoMerge)
                _db.Fresh().LoopRuns.Where(r => r.Id == _run.Id).ExecuteUpdate(s => s.SetProperty(r => r.PrAutoMerge, PrAutoMerge.IldPending));
            var runNode = new LoopRunNode { Id = Guid.NewGuid(), LoopRunId = _run.Id, LoopNodeId = loopNodeId, Status = LoopRunNodeStatus.WaitingHuman };
            var real = new LoopRunStore(_db.Fresh());
            _runs = PrRunSeed.OverRealWrites(real);
            _runs.Setup(s => s.TrySetPrAutoMergeAsync(It.IsAny<Guid>(), It.IsAny<PrAutoMerge?>(), It.IsAny<PrAutoMerge>(), It.IsAny<string?>()))
                .Returns((Guid id, PrAutoMerge? expected, PrAutoMerge next, string? error) => real.TrySetPrAutoMergeAsync(id, expected, next, error));
            _runs.Setup(s => s.GetPrAwaitingMergeRunsAsync()).ReturnsAsync(new[] { _run });
            _runs.Setup(s => s.GetRunNodeAsync(_run.Id, loopNodeId)).ReturnsAsync(runNode);
            _runs.Setup(s => s.GetEdgesForNodeIdsAsync(It.IsAny<IReadOnlyList<Guid>>()))
                .ReturnsAsync(wiredEdges.Select(name => new LoopNodeEdge
                {
                    Id = Guid.NewGuid(), SourceNodeId = loopNodeId, TargetNodeId = Guid.NewGuid(), EdgeType = EdgeType.Custom, Name = name,
                }).ToArray());
            _engine.Setup(e => e.SignalNodeResultAsync(_run.Id, runNode.Id, It.IsAny<NodeSignal>(), It.IsAny<bool>()))
                .Callback<Guid, Guid, NodeSignal, bool>((_, _, signal, _) => Fired.Add(signal))
                .Returns(Task.CompletedTask);
            _remote.Setup(r => r.MergePullRequestAsync(RepoUrl, "7", It.IsAny<string?>())).ReturnsAsync(true);
            _workItems.Setup(w => w.GetWorkItemAsync("wi-1")).ReturnsAsync(
                new WorkItemView { Id = "wi-1", Permissions = new RemoteWorkItemPermissions { Merge = RemoteWorkItemPermissionState.Allow } });
        }

        public async Task PollAsync(RemotePrSnapshot snapshot)
        {
            _remote.Setup(r => r.GetPullRequestSnapshotAsync(RepoUrl, "7")).ReturnsAsync(snapshot);
            await new PrStatusPollService(_runs.Object, _remote.Object, _engine.Object, Mock.Of<IRunNotifier>(),
                NullLogger<PrStatusPollService>.Instance, _workItems.Object, null, null, Feed).PollOnceAsync();
        }

        public void Merged() => _remote.Verify(r => r.MergePullRequestAsync(RepoUrl, "7", "aaa"), Times.Once);

        public void Dispose() => _db.Dispose();
    }

    [Fact]
    public async Task Green_ci_wakes_once_and_repeat_polls_with_the_same_head_do_not()
    {
        using var h = new Harness();

        await h.PollAsync(Snapshot(RemotePrCiStatus.Pending, "aaa"));
        Assert.Empty(h.Feed.Published);
        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));

        var change = Assert.Single(h.Feed.Published);
        Assert.Equal(WorkItemChangeKind.PrChecksFinished, change.Kind);
        Assert.Equal((PrUrl, "aaa", RemotePrCiStatus.Passed), (change.PrUrl, change.HeadSha, change.Ci));
    }

    [Fact]
    public async Task A_failure_followed_by_green_ci_on_the_same_head_wakes_again()
    {
        using var h = new Harness();

        await h.PollAsync(Snapshot(RemotePrCiStatus.Failed, "aaa", Failing));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));

        Assert.Equal(new RemotePrCiStatus?[] { RemotePrCiStatus.Failed, RemotePrCiStatus.Passed }, h.Feed.Published.Select(c => c.Ci));
    }

    [Fact]
    public async Task Green_ci_waits_for_mergeability_to_be_known_then_wakes_once()
    {
        using var h = new Harness();

        await h.PollAsync(UnknownShape(Snapshot(RemotePrCiStatus.Passed, "aaa")));
        Assert.Empty(h.Feed.Published);
        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));

        Assert.Null(Assert.Single(h.Feed.Published).MergeRefusal);
    }

    [Fact]
    public async Task A_standing_seen_again_after_an_unknown_tick_is_not_announced_twice()
    {
        using var h = new Harness();

        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));
        await h.PollAsync(UnknownShape(Snapshot(RemotePrCiStatus.Passed, "aaa")));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));

        Assert.Single(h.Feed.Published);
    }

    [Fact]
    public async Task A_refusal_seen_again_after_an_unknown_tick_is_not_announced_twice()
    {
        using var h = new Harness();

        await h.PollAsync(BlockedShape(Snapshot(RemotePrCiStatus.Passed, "aaa")));
        await h.PollAsync(UnknownShape(Snapshot(RemotePrCiStatus.Passed, "aaa")));
        await h.PollAsync(BlockedShape(Snapshot(RemotePrCiStatus.Passed, "aaa")));

        Assert.Single(h.Feed.Published);
    }

    [Fact]
    public async Task A_refusal_on_green_ci_is_published_and_the_clearing_of_it_wakes_again()
    {
        using var h = new Harness();

        await h.PollAsync(BlockedShape(Snapshot(RemotePrCiStatus.Passed, "aaa")));
        await h.PollAsync(BlockedShape(Snapshot(RemotePrCiStatus.Passed, "aaa")));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));

        Assert.Equal(2, h.Feed.Published.Count);
        Assert.False(string.IsNullOrEmpty(h.Feed.Published[0].MergeRefusal));
        Assert.Null(h.Feed.Published[1].MergeRefusal);
    }

    [Fact]
    public async Task Green_ci_with_changes_requested_publishes_a_refusal_and_does_not_say_merge_is_allowed()
    {
        using var h = new Harness();

        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa") with { ChangesRequested = true });

        var change = Assert.Single(h.Feed.Published);
        Assert.Contains("requested changes", change.MergeRefusal);
        var text = ChatWakeUpText.Render([new ChatWakeUp
        {
            Id = Guid.NewGuid(), ChatSessionId = Guid.NewGuid(), WorkItemId = "wi-1", Kind = change.Kind.ToString(), CreatedAt = DateTime.UtcNow,
            Payload = System.Text.Json.JsonSerializer.Serialize(change),
        }]);
        Assert.DoesNotContain("is now allowed", text);
    }

    [Fact]
    public async Task A_new_push_followed_by_green_ci_wakes_again()
    {
        using var h = new Harness();

        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Pending, "bbb"));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "bbb"));

        Assert.Equal(new[] { "aaa", "bbb" }, h.Feed.Published.Select(c => c.HeadSha));
    }

    [Fact]
    public async Task A_failure_with_on_ci_failed_wired_fires_the_edge_and_publishes_nothing()
    {
        using var h = new Harness(wiredEdges: LoopOutputs.OnCiFailed);

        await h.PollAsync(Snapshot(RemotePrCiStatus.Pending, "aaa"));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Failed, "aaa", Failing));

        Assert.Single(h.Fired);
        Assert.Empty(h.Feed.Published);
    }

    [Fact]
    public async Task A_failure_with_no_edge_wired_wakes_the_chat_with_the_failed_checks()
    {
        using var h = new Harness();

        await h.PollAsync(Snapshot(RemotePrCiStatus.Pending, "aaa"));
        await h.PollAsync(Snapshot(RemotePrCiStatus.Failed, "aaa", Failing));

        var change = Assert.Single(h.Feed.Published);
        Assert.Equal(RemotePrCiStatus.Failed, change.Ci);
        Assert.Contains("build", change.FailedChecks);
        Assert.Contains("42", change.FailedChecks);
    }

    [Fact]
    public async Task An_auto_merge_pull_request_merged_on_the_same_tick_publishes_nothing()
    {
        using var h = new Harness(autoMerge: true);

        await h.PollAsync(Snapshot(RemotePrCiStatus.Passed, "aaa"));

        Assert.Empty(h.Feed.Published);
        h.Merged();
    }

    [Fact]
    public void The_turn_says_what_finished_and_what_the_chat_can_do()
    {
        string Render(WorkItemChange change) => ChatWakeUpText.Render([new ChatWakeUp
        {
            Id = Guid.NewGuid(), ChatSessionId = Guid.NewGuid(), WorkItemId = "wi-1", Kind = change.Kind.ToString(), CreatedAt = DateTime.UtcNow,
            Payload = System.Text.Json.JsonSerializer.Serialize(change),
        }]);

        var passed = Render(new WorkItemChange("wi-1", null, WorkItemChangeKind.PrChecksFinished, PrUrl: PrUrl, HeadSha: "aaa", Ci: RemotePrCiStatus.Passed));
        Assert.Contains($"CI passed on PR {PrUrl} at aaa", passed);
        Assert.Contains("merge_pull_request", passed);
        Assert.DoesNotContain("refused", passed);

        var blocked = Render(new WorkItemChange("wi-1", null, WorkItemChangeKind.PrChecksFinished, PrUrl: PrUrl, HeadSha: "aaa",
            Ci: RemotePrCiStatus.Passed, MergeRefusal: "The pull request has a merge conflict."));
        Assert.Contains("CI passed", blocked);
        Assert.Contains("still refused: The pull request has a merge conflict.", blocked);

        var failed = Render(new WorkItemChange("wi-1", null, WorkItemChangeKind.PrChecksFinished, PrUrl: PrUrl, HeadSha: "aaa",
            Ci: RemotePrCiStatus.Failed, FailedChecks: "### build — failure\ncheck id: 42"));
        Assert.Contains($"CI failed on PR {PrUrl} at aaa", failed);
        Assert.Contains("### build — failure", failed);
    }
}
