using ILD.Data.Entities;
using Microsoft.EntityFrameworkCore;
using ILD.Core.Services.Implementations;
using ILD.Data;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.DTOs;
using ILD.Data.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace ILD.Tests;

/// <summary>
/// Regression tests for the feedback-resume path: when a parked feedback node is
/// resumed via <see cref="ILoopEngine.SignalNodeResultAsync"/>, the run returns to
/// <see cref="LoopRunStatus.Running"/> and the work item must be moved back out of
/// the HumanFeedback column. Both the automated PR/CI poller and an actual human
/// response funnel through the same handler, so both are covered here.
/// </summary>
public class EngineFeedbackResumeTransitionTests
{
    private const string PrUrl = "https://github.com/team/repo/pull/7";

    private static RemotePrSnapshot CiFailedSnapshot()
        => new("t", "b", "open", false, null, null, RemotePrCiStatus.Failed,
            new[] { new RemotePrCheck("build", "failure", "https://ci/1", "tsc: 3 errors", "991") },
            false, false, Array.Empty<RemotePrConversationEntry>(), DateTime.UtcNow);

    [Fact]
    public async Task PrStatusPoll_firing_on_ci_failed_moves_work_item_back_to_Running()
    {
        // Automated path, zero human involvement: a PR node parks in
        // PrAwaitingMerge (work item -> HumanFeedback), the PR poller sees CI red
        // and fires the wired on_ci_failed edge through SignalNodeResultAsync. The
        // run must resume to Running AND the work item must be transitioned back.
        using var h = new LoopEngineHarness();
        h.AddNode("pr", NodeType.PR);
        h.AddNode("coder", NodeType.Cmd);
        h.AddEdge("pr", "coder", EdgeType.Custom, LoopOutputs.OnCiFailed);

        var prExec = new ScriptedExecutor(NodeType.PR,
            new NodeOutcome.NodeStarting("open pr"),
            new NodeOutcome.WaitingAction(HumanFeedbackReasons.PrAwaitingMerge, "prompt"));
        prExec.Then(
            new NodeOutcome.NodeStarting("re-entry"),
            new NodeOutcome.Success(EdgeType.Custom, "ci-failed", LoopOutputs.OnCiFailed));
        h.Registry.Register(prExec);
        h.Registry.Register(new ScriptedExecutor(NodeType.Cmd,
            new NodeOutcome.NodeStarting("coder"),
            new NodeOutcome.Terminal("done")));

        h.SeedRun("pr");
        await h.RunAsync();

        // The PR executor parks awaiting merge; the real node also records the PR
        // URL on the run, which the poller keys off to discover the parked run.
        var parked = h.ReloadRun();
        Assert.Equal(LoopRunStatus.WaitingHuman, parked.Status);
        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, parked.HumanFeedbackReason);
        var tracked = h.Db.Context.LoopRuns.First(r => r.Id == h.RunId);
        tracked.PrUrl = PrUrl;
        h.Db.Context.SaveChanges();

        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.GetPullRequestSnapshotAsync("https://github.com/team/repo", "7"))
            .ReturnsAsync(CiFailedSnapshot());
        var poller = new PrStatusPollService(
            h.Db.LoopRuns, remote.Object, h.Engine, new Mock<IRunNotifier>().Object,
            NullLogger<PrStatusPollService>.Instance, new AgentTerminalHolds());

        await poller.PollOnceAsync(TestContext.Current.CancellationToken);

        // Let the resumed run drive to completion so no transition is in flight
        // while we assert.
        await h.WaitUntilIdleAsync();

        // The single Running transition is the one the resume must perform; the
        // core loop itself never transitions a work item to Running.
        h.WorkItemsMock.Verify(m => m.TransitionAsync(
            It.IsAny<WorkItemActor>(), h.WorkItemId, RemoteWorkItemStatus.Running,
            It.IsAny<string?>(), It.IsAny<string?>(), h.RunId, It.IsAny<string?>()), Times.Once);
    }

    [Fact]
    public async Task Human_response_moves_work_item_back_to_Running()
    {
        // Human path: park at a Human node (work item -> HumanFeedback), a human
        // signals a response, the run resumes and the work item must follow.
        using var h = new LoopEngineHarness();
        h.AddNode("h", NodeType.Human);
        h.AddNode("after", NodeType.Cmd);
        h.AddEdge("h", "after", EdgeType.Custom, "Respond");

        var humanExec = new ScriptedExecutor(NodeType.Human,
            new NodeOutcome.NodeStarting("ask"),
            new NodeOutcome.WaitingAction("Awaiting input", "prompt"));
        humanExec.Then(
            new NodeOutcome.NodeStarting("re-entry"),
            new NodeOutcome.Success(EdgeType.Custom, "human-said-yes", "Respond"));
        h.Registry.Register(humanExec);
        h.Registry.Register(new ScriptedExecutor(NodeType.Cmd,
            new NodeOutcome.NodeStarting("after"),
            new NodeOutcome.Terminal("done")));

        h.SeedRun("h");
        await h.RunAsync();

        Assert.Equal(LoopRunStatus.WaitingHuman, h.ReloadRun().Status);
        var waitingNode = h.ReloadRunNodes().Single(rn => rn.Status == LoopRunNodeStatus.WaitingHuman);

        await h.Engine.SignalNodeResultAsync(h.RunId, waitingNode.Id,
            NodeSignal.Custom("Respond", "user-text"));

        await h.WaitUntilIdleAsync();

        h.WorkItemsMock.Verify(m => m.TransitionAsync(
            It.IsAny<WorkItemActor>(), h.WorkItemId, RemoteWorkItemStatus.Running,
            It.IsAny<string?>(), It.IsAny<string?>(), h.RunId, It.IsAny<string?>()), Times.Once);
        Assert.Equal(LoopRunStatus.Completed, h.ReloadRun().Status);
    }

    [Fact]
    public async Task A_signalled_run_is_driven_on_when_its_work_item_cannot_be_moved()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("h", NodeType.Human);
        h.AddNode("after", NodeType.Cmd);
        h.AddEdge("h", "after", EdgeType.Custom, "Respond");
        var humanExec = new ScriptedExecutor(NodeType.Human,
            new NodeOutcome.NodeStarting("ask"),
            new NodeOutcome.WaitingAction("Awaiting input", "prompt"));
        humanExec.Then(
            new NodeOutcome.NodeStarting("re-entry"),
            new NodeOutcome.Success(EdgeType.Custom, "human-said-yes", "Respond"));
        h.Registry.Register(humanExec);
        h.Registry.Register(new ScriptedExecutor(NodeType.Cmd,
            new NodeOutcome.NodeStarting("after"),
            new NodeOutcome.Terminal("done")));
        h.SeedRun("h");
        await h.RunAsync();
        var waitingNode = h.ReloadRunNodes().Single(rn => rn.Status == LoopRunNodeStatus.WaitingHuman);
        h.WorkItemsMock.Setup(m => m.TransitionAsync(
                It.IsAny<WorkItemActor>(), h.WorkItemId, RemoteWorkItemStatus.Running,
                It.IsAny<string?>(), It.IsAny<string?>(), h.RunId, It.IsAny<string?>()))
            .ThrowsAsync(new HttpRequestException("unreachable"));

        await h.Engine.SignalNodeResultAsync(h.RunId, waitingNode.Id, NodeSignal.Custom("Respond", "user-text"));
        await h.WaitUntilIdleAsync();

        Assert.Equal(LoopRunStatus.Completed, h.ReloadRun().Status);
    }

    [Theory]
    [InlineData(LoopOutputs.OnComment)]
    [InlineData(LoopOutputs.OnRejected)]
    public async Task What_an_interrupted_signal_was_to_hand_over_is_handed_over_on_the_next_poll(string edge)
    {
        using var h = new LoopEngineHarness();
        h.AddNode("pr", NodeType.PR);
        h.AddNode("coder", NodeType.Cmd);
        h.AddEdge("pr", "coder", EdgeType.Custom, edge);
        var prExec = new ScriptedExecutor(NodeType.PR,
            new NodeOutcome.NodeStarting("open pr"),
            new NodeOutcome.WaitingAction(HumanFeedbackReasons.PrAwaitingMerge, "prompt"));
        prExec.Then(
            new NodeOutcome.NodeStarting("re-entry"),
            new NodeOutcome.Success(EdgeType.Custom, "handed", edge));
        h.Registry.Register(prExec);
        h.Registry.Register(new ScriptedExecutor(NodeType.Cmd,
            new NodeOutcome.NodeStarting("coder"),
            new NodeOutcome.Terminal("done")));
        h.SeedRun("pr");
        await h.RunAsync();
        var tracked = h.Db.Context.LoopRuns.First(r => r.Id == h.RunId);
        tracked.PrUrl = PrUrl;
        h.Db.Context.SaveChanges();
        await h.Db.LoopRuns.SetPrCommentLedgerAsync(h.RunId, PrCommentLedgerJson.Serialize(PrCommentLedger.Empty));
        // The poller reads through h.Db.LoopRuns, whose tracked run would not show the ledger just written.
        h.Db.Context.ChangeTracker.Clear();

        var at = new DateTime(2026, 9, 19, 12, 0, 0, DateTimeKind.Utc);
        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.GetPullRequestSnapshotAsync("https://github.com/team/repo", "7"))
            .ReturnsAsync(new RemotePrSnapshot("t", "b", "open", false, null, null, RemotePrCiStatus.None,
                Array.Empty<RemotePrCheck>(), false, edge == LoopOutputs.OnRejected,
                new[] { new RemotePrConversationEntry("review", "alice", "no", at, "CHANGES_REQUESTED") }, DateTime.UtcNow));
        remote.Setup(r => r.GetPullRequestReviewLedgerAsync("https://github.com/team/repo", "7"))
            .ReturnsAsync(new RemotePrReviewLedger([],
                [new("issue", "10", null, null, null, null, "please rename it", "alice", null, at, false, false)], "head", null));
        var poller = new PrStatusPollService(
            h.Db.LoopRuns, remote.Object, h.Engine, new Mock<IRunNotifier>().Object,
            NullLogger<PrStatusPollService>.Instance, new AgentTerminalHolds());
        LoopRun Row() => h.Db.Fresh().LoopRuns.Single(r => r.Id == h.RunId);

        // The write that resumes the run fails, after whatever was to be handed over has been written.
        await h.Db.Context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER interrupt BEFORE UPDATE ON LoopRuns WHEN NEW.Status <> OLD.Status BEGIN SELECT RAISE(ABORT, 'interrupted'); END",
            TestContext.Current.CancellationToken);
        await poller.PollOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(LoopRunStatus.WaitingHuman, Row().Status);
        Assert.Empty(PrCommentLedgerJson.TryParse(Row().PrCommentLedger)!.DeliveredIds);
        Assert.Null(Row().PrReviewCountedAt);

        await h.Db.Context.Database.ExecuteSqlRawAsync("DROP TRIGGER interrupt", TestContext.Current.CancellationToken);
        await poller.PollOnceAsync(TestContext.Current.CancellationToken);
        await h.WaitUntilIdleAsync();

        Assert.Equal(LoopRunStatus.Completed, Row().Status);
        if (edge == LoopOutputs.OnComment)
            Assert.NotEmpty(PrCommentLedgerJson.TryParse(Row().PrCommentLedger)!.DeliveredIds);
        else
            Assert.Equal(at, Row().PrReviewCountedAt);
    }

    [Fact]
    public async Task Rejected_signal_does_not_transition_work_item()
    {
        // Edge case: a signal targeting a node that is not WaitingHuman is rejected
        // before any state change, so no spurious Running transition must fire.
        using var h = new LoopEngineHarness();
        h.AddNode("h", NodeType.Human);

        h.Registry.Register(new ScriptedExecutor(NodeType.Human,
            new NodeOutcome.NodeStarting("ask"),
            new NodeOutcome.WaitingAction("Awaiting input", "prompt")));

        h.SeedRun("h");
        await h.RunAsync();

        await h.Engine.SignalNodeResultAsync(h.RunId, Guid.NewGuid(),
            new NodeSignal(ExternalActionResultType.Success, Output: "user-text"));
        // A refused signal is not even made, so nothing it was to hand over is used up.
        await h.Engine.SignalNodeResultAsync(h.RunId, Guid.NewGuid(),
            (_, _) => throw new InvalidOperationException("made a signal the run cannot take"));

        await h.WaitUntilIdleAsync();
        Assert.Equal(LoopRunStatus.WaitingHuman, h.ReloadRun().Status);
        h.WorkItemsMock.Verify(m => m.TransitionAsync(
            It.IsAny<WorkItemActor>(), It.IsAny<string>(), RemoteWorkItemStatus.Running,
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Never);
    }

    [Theory]
    [InlineData("{\"outputs\":[{\"name\":\"on_ci_failed\",\"reserved\":true}]}")]
    [InlineData("{\"outputs\":[{\"name\":\"on_ci_failed\",\"reserved\":true,\"visible\":false}]}")]
    public async Task PrStatusPoll_fires_a_reserved_output_that_is_hidden_from_the_person_answering(string prConfig)
    {
        using var h = new LoopEngineHarness();
        var pr = h.AddNode("pr", NodeType.PR);
        pr.Config = prConfig;
        h.Db.Context.SaveChanges();
        h.AddNode("coder", NodeType.Cmd);
        h.AddEdge("pr", "coder", EdgeType.Custom, LoopOutputs.OnCiFailed);

        var prExec = new ScriptedExecutor(NodeType.PR,
            new NodeOutcome.NodeStarting("open pr"),
            new NodeOutcome.WaitingAction(HumanFeedbackReasons.PrAwaitingMerge, "prompt"));
        prExec.Then(
            new NodeOutcome.NodeStarting("re-entry"),
            new NodeOutcome.Success(EdgeType.Custom, "ci-failed", LoopOutputs.OnCiFailed));
        h.Registry.Register(prExec);
        h.Registry.Register(new ScriptedExecutor(NodeType.Cmd,
            new NodeOutcome.NodeStarting("coder"),
            new NodeOutcome.Terminal("done")));

        h.SeedRun("pr");
        await h.RunAsync();
        var tracked = h.Db.Context.LoopRuns.First(r => r.Id == h.RunId);
        tracked.PrUrl = PrUrl;
        h.Db.Context.SaveChanges();

        var remote = new Mock<IRemoteProvider>();
        remote.Setup(r => r.GetPullRequestSnapshotAsync("https://github.com/team/repo", "7"))
            .ReturnsAsync(CiFailedSnapshot());
        var poller = new PrStatusPollService(
            h.Db.LoopRuns, remote.Object, h.Engine, new Mock<IRunNotifier>().Object,
            NullLogger<PrStatusPollService>.Instance, new AgentTerminalHolds());

        await poller.PollOnceAsync(TestContext.Current.CancellationToken);
        await h.WaitUntilIdleAsync();

        h.WorkItemsMock.Verify(m => m.TransitionAsync(
            It.IsAny<WorkItemActor>(), h.WorkItemId, RemoteWorkItemStatus.HumanFeedback,
            It.IsAny<string?>(), LoopOutputs.OnCiFailed,
            It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Once);
        var last = h.ReloadRunNodes().OrderBy(n => n.StartedAt).Last();
        Assert.Equal(h.NodesById["coder"].Id, last.LoopNodeId);
        Assert.Equal(LoopRunStatus.Completed, h.ReloadRun().Status);
    }
}
