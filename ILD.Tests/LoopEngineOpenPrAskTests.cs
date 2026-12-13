using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;
using Moq;

namespace ILD.Tests;

/// <summary>The park the PR node makes to ask whether to open a pull request, as the engine records it and takes its answer.</summary>
public class LoopEngineOpenPrAskTests
{
    private static async Task<LoopEngineHarness> ParkedOnTheAskAsync()
    {
        var h = new LoopEngineHarness();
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
}
