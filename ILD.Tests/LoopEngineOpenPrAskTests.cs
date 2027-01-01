using ILD.Core.Services.Implementations;
using ILD.Core.Services.Implementations.Executors;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using ILD.Tests.Fakes;
using Moq;

namespace ILD.Tests;

/// <summary>The park the PR node makes to ask whether to open a pull request, as the engine records it and takes its answer.</summary>
public class LoopEngineOpenPrAskTests
{
    private static async Task<LoopEngineHarness> ParkedOnTheAskAsync()
    {
        var h = new LoopEngineHarness(configure: services => services.AddSingleton<IRequestEvents>(sp =>
            new RequestEvents(new RequestStore(sp.GetRequiredService<AppDbContext>()), sp.GetRequiredService<IWorkItemNotifier>())));
        h.AddNode("pr", NodeType.PR);
        h.AddNode("fix", NodeType.AI);
        h.AddEdge("pr", "fix", EdgeType.Custom, "on_rejected");
        h.AddEdge("pr", "fix", EdgeType.Custom, "send_back");
        var pr = new ScriptedExecutor(NodeType.PR);
        pr.Then(new NodeOutcome.NodeStarting("open"),
            new NodeOutcome.WaitingAction(HumanFeedbackReasons.OpenPrAwaitingApproval, "preview", "OnSuccess,OnFailure"));
        pr.Then(new NodeOutcome.WaitingAction(HumanFeedbackReasons.PrAwaitingMerge, "merge"));
        h.Registry.Register(pr);
        h.SeedRun("pr");
        await h.RunAsync();
        return h;
    }

    [Fact]
    public async Task The_ask_parks_the_run_under_its_own_reason_with_the_preview_as_its_content()
    {
        using var h = await ParkedOnTheAskAsync();

        var run = h.ReloadRun();
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
        Assert.Equal(HumanFeedbackReasons.OpenPrAwaitingApproval, run.HumanFeedbackReason);
        var visit = Assert.Single(h.ReloadRunNodes());
        Assert.Equal("preview", visit.Output);
        // The PR node's own outputs (send_back, on_rejected) are not answers to this question.
        h.WorkItemsMock.Verify(m => m.TransitionAsync(
            It.IsAny<ILD.Core.Services.Remote.WorkItemActor>(), It.IsAny<string>(),
            ILD.Core.Services.Remote.RemoteWorkItemStatus.HumanFeedback,
            It.IsAny<string?>(), "OnSuccess,OnFailure", It.IsAny<Guid?>(), HumanFeedbackReasons.OpenPrAwaitingApproval), Times.Once);
    }

    [Fact]
    public async Task With_on_rejected_unwired_the_ask_offers_only_the_yes()
    {
        var feed = new ILD.Core.Services.Implementations.WorkItemChangeFeed();
        var seen = new List<WorkItemChange>();
        feed.Subscribe(change => { seen.Add(change); return Task.CompletedTask; });
        using var h = new LoopEngineHarness(configure: services =>
        {
            services.AddSingleton<IWorkItemChangeFeed>(feed);
            services.AddSingleton<IRequestEvents>(sp =>
                new RequestEvents(new RequestStore(sp.GetRequiredService<AppDbContext>()), sp.GetRequiredService<IWorkItemNotifier>()));
        });
        h.AddNode("pr", NodeType.PR);
        h.AddNode("fix", NodeType.AI);
        h.AddEdge("pr", "fix", EdgeType.Custom, "send_back");
        var pr = new ScriptedExecutor(NodeType.PR);
        pr.Then(new NodeOutcome.NodeStarting("open"),
            new NodeOutcome.WaitingAction(HumanFeedbackReasons.OpenPrAwaitingApproval, "preview", "OnSuccess,OnFailure"));
        h.Registry.Register(pr);
        h.SeedRun("pr");

        await h.RunAsync();

        // A no would leave through on_rejected, which leads nowhere here, so it is not offered.
        h.WorkItemsMock.Verify(m => m.TransitionAsync(
            It.IsAny<ILD.Core.Services.Remote.WorkItemActor>(), It.IsAny<string>(),
            ILD.Core.Services.Remote.RemoteWorkItemStatus.HumanFeedback,
            It.IsAny<string?>(), "OnSuccess", It.IsAny<Guid?>(), HumanFeedbackReasons.OpenPrAwaitingApproval), Times.Once);
        await ((ILD.Core.Services.Implementations.LoopEngine)h.Engine).FlushPublishedChangesAsync();
        Assert.Equal(["OnSuccess → opens the pull request"], Assert.Single(seen).Outputs!);
    }

    [Fact]
    public async Task The_answer_that_opened_the_pull_request_does_not_reach_the_merge_park()
    {
        using var h = await ParkedOnTheAskAsync();
        var waiting = h.ReloadRunNodes().Single(rn => rn.Status == LoopRunNodeStatus.WaitingHuman);

        await h.Engine.DeliverHumanFeedbackAsync(h.RunId, waiting.Id, NodeSignal.Success("go"), "go", null, null);
        await h.WaitUntilIdleAsync();

        var run = h.ReloadRun();
        Assert.Equal(HumanFeedbackReasons.PrAwaitingMerge, run.HumanFeedbackReason);
        Assert.Null(run.ExternalActionResult);
        Assert.Equal(ExternalActionResultType.Success, run.ExternalActionResultType);
        Assert.Null(run.ExternalActionEdgeName);
    }

    private static async Task<Request> AskedAtAsync(LoopEngineHarness h, bool recordVisit = true)
    {
        var visit = h.ReloadRunNodes().Single(rn => rn.Status == LoopRunNodeStatus.WaitingHuman);
        var service = ServiceOver(h, new Mock<IWorkItemManager>());
        return (await service.CreateAsync(new NewRequest(
            RequestKinds.OpenPr, h.WorkItemId, $"{RequestKinds.OpenPr}:{h.WorkItemId}", new RequestPayloads.OpenPr(h.RunId, "b", "main", "t", "d").ToJson(), null,
            RequesterKinds.Run, h.RunId, null, RunNodeId: recordVisit ? visit.Id : null), TestContext.Current.CancellationToken)).Request!;
    }

    private static RequestService ServiceOver(LoopEngineHarness h, Mock<IWorkItemManager> manager)
        => new(new RequestStore(h.Db.Context), h.Services.GetRequiredService<IRequestEvents>(), manager.Object, new Mock<IIssueTracker>().Object,
            new Mock<IGlobalVariableStore>().Object, new Mock<ILoopTemplateManager>().Object, h.Db.LoopRuns);

    private static async Task<string> StateOfAsync(LoopEngineHarness h, Guid id)
        => (await new RequestStore(h.Db.Context).GetAsync(id, TestContext.Current.CancellationToken))!.State;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_long_reason_for_a_no_reaches_the_next_node_and_the_run_digest_whole(bool decidedByChat)
    {
        var node = new PrNodeBuilder();
        string? received = null;
        using var h = new LoopEngineHarness(configure: services => services.AddSingleton<IRequestEvents>(sp =>
            new RequestEvents(new RequestStore(sp.GetRequiredService<AppDbContext>()), sp.GetRequiredService<IWorkItemNotifier>())));
        h.AddNode("pr", NodeType.PR);
        h.AddNode("fix", NodeType.AI);
        h.AddEdge("pr", "fix", EdgeType.Custom, LoopOutputs.OnRejected);
        var ask = new ScriptedExecutor(NodeType.PR, new NodeOutcome.NodeStarting("open"),
            new NodeOutcome.WaitingAction(HumanFeedbackReasons.OpenPrAwaitingApproval, "preview", "OnSuccess,OnFailure"));
        h.Registry.Register(new StubExecutor(NodeType.PR, ctx => ctx.Run.ExternalActionResult is null
            ? ask.ExecuteAsync(ctx)
            : new PRNodeExecutor().ExecuteAsync(ctx with { Services = node.Services() })));
        h.Registry.Register(new StubExecutor(NodeType.AI, ctx =>
        {
            received = ctx.Run.PreviousNodeOutput;
            return new ScriptedExecutor(NodeType.AI, new NodeOutcome.NodeStarting("fix")).ExecuteAsync(ctx);
        }));
        h.SeedRun("pr");
        await h.RunAsync();
        var asked = await AskedAtAsync(h);
        var manager = new Mock<IWorkItemManager>();
        manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(h.WorkItemId, h.RunId, It.IsAny<Guid>(), "OnFailure", It.IsAny<string>(), It.IsAny<WorkItemActor?>(), true))
            .Returns(async (string _, Guid runId, Guid visit, string _, string input, WorkItemActor? by, bool _) =>
            {
                var answer = WorkItemAnswers.HumanAnswer.Rejection(input);
                await h.Engine.DeliverHumanFeedbackAsync(runId, visit, answer.Signal, answer.Feedback, answer.EdgeName, by);
                return true;
            });
        var reason = new string('r', 4980) + " and the last point";

        var decision = await ServiceOver(h, manager).RejectAsync(asked.Id, reason,
            decidedByChat ? WorkItemActor.Chat("alice", Guid.NewGuid()) : TestActors.Human, TestContext.Current.CancellationToken);
        await h.WaitUntilIdleAsync();

        Assert.Equal(RequestDecisionOutcome.Rejected, decision.Outcome);
        Assert.EndsWith(reason, received);
        var digest = await new LoopRunDigestService(h.Db.Context).GetAsync(h.RunId, fullText: true, TestContext.Current.CancellationToken);
        Assert.Contains(digest!.Feedback, f => f.Kind == "received" && f.Text!.EndsWith(reason));
    }

    private sealed class StubExecutor(NodeType type, Func<NodeExecutionContext, IAsyncEnumerable<NodeOutcome>> run) : INodeExecutor
    {
        public NodeType NodeType => type;

        public IAsyncEnumerable<NodeOutcome> ExecuteAsync(NodeExecutionContext ctx) => run(ctx);
    }

    [Fact]
    public async Task Retrying_the_run_from_a_node_makes_the_pending_ask_stale()
    {
        using var h = await ParkedOnTheAskAsync();
        var asked = await AskedAtAsync(h);
        var visit = h.ReloadRunNodes().Single();

        await h.Engine.RetryFromNodeAsync(h.RunId, visit.Id);
        await h.WaitUntilIdleAsync();

        Assert.Equal(RequestStates.Stale, await StateOfAsync(h, asked.Id));
    }

    [Fact]
    public async Task An_answer_given_to_the_ask_without_its_request_makes_the_request_stale()
    {
        using var h = await ParkedOnTheAskAsync();
        var asked = await AskedAtAsync(h);
        var visit = h.ReloadRunNodes().Single();

        await h.Engine.DeliverHumanFeedbackAsync(h.RunId, visit.Id, NodeSignal.Success("go"), "go", null, null);
        await h.WaitUntilIdleAsync();

        Assert.Equal(RequestStates.Stale, await StateOfAsync(h, asked.Id));
    }

    [Fact]
    public async Task An_answer_given_to_the_ask_makes_a_request_with_no_visit_id_stale_too()
    {
        using var h = await ParkedOnTheAskAsync();
        var asked = await AskedAtAsync(h, recordVisit: false);
        var visit = h.ReloadRunNodes().Single();

        await h.Engine.DeliverHumanFeedbackAsync(h.RunId, visit.Id, NodeSignal.Success("go"), "go", null, null);
        await h.WaitUntilIdleAsync();

        Assert.Equal(RequestStates.Stale, await StateOfAsync(h, asked.Id));
    }

    [Fact]
    public async Task After_a_restart_the_run_stays_parked_on_the_ask_and_approving_it_still_delivers()
    {
        using var h = await ParkedOnTheAskAsync();
        var asked = await AskedAtAsync(h);
        var visit = h.ReloadRunNodes().Single();
        var manager = new Mock<IWorkItemManager>();
        manager.Setup(m => m.SubmitHumanFeedbackAnswerAsync(h.WorkItemId, h.RunId, visit.Id, "OnSuccess", string.Empty, TestActors.Human, true)).ReturnsAsync(true);
        var service = ServiceOver(h, manager);
        // The harness's own context still tracks the run as seeded.
        h.Db.Context.ChangeTracker.Clear();
        var recovery = new RecoveryManager(h.WorkItemsMock.Object, h.Db.LoopRuns, h.Db.Providers,
            new Mock<IRepositoryManager>().Object, h.Engine, h.Services.GetRequiredService<IEventLogService>(), TestActors.Instance);

        Assert.DoesNotContain(h.RunId, await recovery.GetRecoverableRunIdsAsync());
        Assert.False(await recovery.RecoverRunAsync(h.RunId));
        await h.WaitUntilIdleAsync();

        Assert.Equal(RequestStates.Pending, await StateOfAsync(h, asked.Id));
        Assert.Equal(HumanFeedbackReasons.OpenPrAwaitingApproval, h.ReloadRun().HumanFeedbackReason);
        Assert.Equal(asked.Id, (await service.PendingOpenPrAsync(h.WorkItemId, h.RunId, null, TestContext.Current.CancellationToken))?.Id);
        var decision = await service.ApproveAsync(asked.Id, TestActors.Human, TestContext.Current.CancellationToken);
        Assert.Equal(RequestDecisionOutcome.Approved, decision.Outcome);
        manager.Verify(m => m.SubmitHumanFeedbackAnswerAsync(h.WorkItemId, h.RunId, visit.Id, "OnSuccess", string.Empty, TestActors.Human, true), Times.Once);
    }
}
