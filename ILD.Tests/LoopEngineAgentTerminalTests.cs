using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace ILD.Tests;

public sealed class LoopEngineAgentTerminalTests
{
    [Fact]
    public async Task An_open_agent_terminal_refuses_an_answer_until_it_closes()
    {
        var holds = new AgentTerminalHolds();
        using var h = new LoopEngineHarness(configure: services => services.AddSingleton(holds));
        h.AddNode("ask", NodeType.Human);
        h.AddNode("done", NodeType.Cleanup);
        h.AddEdge("ask", "done", EdgeType.OnSuccess);
        h.Registry.Register(new ScriptedExecutor(NodeType.Human,
            new NodeOutcome.NodeStarting("first"), new NodeOutcome.WaitingAction(HumanFeedbackReasons.HumanInputNeeded, "Go on?"))
            .Then(new NodeOutcome.Success(EdgeType.OnSuccess, "yes")));
        h.Registry.Register(new ScriptedExecutor(NodeType.Cleanup, new NodeOutcome.NodeStarting("done"), new NodeOutcome.Success(EdgeType.OnSuccess, "")));
        h.SeedRun("ask");
        await h.RunAsync();
        var asked = Assert.Single(h.ReloadRunNodes());
        Task Answer() => h.Engine.DeliverHumanFeedbackAsync(h.RunId, asked.Id, NodeSignal.Success("yes"), "yes", null, null);

        var terminal = holds.TryOpen(h.RunId)!;
        await Assert.ThrowsAsync<AgentTerminalOpenException>(Answer);
        await Assert.ThrowsAsync<AgentTerminalOpenException>(() => h.Engine.ResumeRunAsync(h.RunId));
        await Assert.ThrowsAsync<AgentTerminalOpenException>(() => h.Engine.ResumeFromHaltAsync(h.RunId, "go"));
        await Assert.ThrowsAsync<AgentTerminalOpenException>(() => h.Engine.RetryFromNodeAsync(h.RunId, asked.Id));
        Assert.Equal(LoopRunStatus.WaitingHuman, h.ReloadRun().Status);

        terminal.Dispose();
        await Answer();
        // The next node is launched after the answer returns, so it is waited for.
        bool WentOn() => h.ReloadRunNodes().Any(n => n.LoopNodeId == h.NodesById["done"].Id);
        await EgressProxyTests.WaitUntilAsync(WentOn);
        await h.WaitUntilIdleAsync();

        Assert.True(WentOn());
    }

    [Fact]
    public async Task Cancelling_a_run_ends_its_agent_terminal_and_waits_for_it()
    {
        var holds = new AgentTerminalHolds();
        using var h = new LoopEngineHarness(configure: services => services.AddSingleton(holds));
        h.AddNode("ask", NodeType.Human);
        h.SeedRun("ask", LoopRunStatus.WaitingHuman);
        var terminal = holds.TryOpen(h.RunId)!;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        terminal.Ending.Register(() => asked.TrySetResult());

        var cancel = h.Engine.CancelRunAsync(h.RunId);
        await asked.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        Assert.False(cancel.IsCompleted);
        terminal.Dispose();
        await cancel.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);

        Assert.False(holds.IsOpen(h.RunId));
        Assert.Equal(LoopRunStatus.Cancelled, h.ReloadRun().Status);
    }
}
