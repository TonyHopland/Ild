using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Enums;

namespace ILD.Tests;

/// <summary>A retry leaves the visit that was waiting as it was; once the node has been visited again, that question is over.</summary>
public class LoopEngineRetriedQuestionTests
{
    [Fact]
    public async Task A_question_retried_into_a_failure_takes_no_answer()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("ask", NodeType.Human);
        h.AddNode("done", NodeType.Cleanup);
        h.AddEdge("ask", "done", EdgeType.OnSuccess);
        h.Registry.Register(new ScriptedExecutor(NodeType.Human,
                new NodeOutcome.NodeStarting("first"), new NodeOutcome.WaitingAction(HumanFeedbackReasons.HumanInputNeeded, "Go on?"))
            .Then(new NodeOutcome.NodeStarting("again"), new NodeOutcome.Fail(EdgeType.OnFailure, "broke")));
        h.SeedRun("ask");
        await h.RunAsync();
        var asked = Assert.Single(h.ReloadRunNodes());

        await h.Engine.RetryFromNodeAsync(h.RunId, asked.Id);
        await h.WaitUntilIdleAsync();

        var run = h.ReloadRun();
        Assert.Equal(HumanFeedbackReasons.NodeFailed, run.HumanFeedbackReason);
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
        Assert.Null(ParkedNode.WaitingVisitOf(run, h.ReloadRunNodes()));
        await Assert.ThrowsAsync<HumanFeedbackRefusedException>(
            () => h.Engine.DeliverHumanFeedbackAsync(h.RunId, asked.Id, NodeSignal.Success("go"), "go", null, null));
        Assert.Equal(LoopRunStatus.WaitingHuman, h.ReloadRun().Status);
    }
}
