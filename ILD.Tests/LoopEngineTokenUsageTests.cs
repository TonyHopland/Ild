using ILD.Core.Services.Interfaces;
using ILD.Data.DTOs;
using ILD.Data.Enums;

namespace ILD.Tests;

public class LoopEngineTokenUsageTests
{
    [Fact]
    public async Task Persists_token_usage_from_a_successful_node_onto_the_run_node()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("s", NodeType.Start);
        h.AddNode("a", NodeType.AI);
        h.AddNode("c", NodeType.Cleanup);
        h.AddEdge("s", "a", EdgeType.OnSuccess);
        h.AddEdge("a", "c", EdgeType.OnSuccess);

        h.Registry.Register(new ScriptedExecutor(NodeType.Start,
            new NodeOutcome.NodeStarting("start"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "worktree=/tmp/x")));
        h.Registry.Register(new ScriptedExecutor(NodeType.AI,
            new NodeOutcome.NodeStarting("ai"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "ai output", Usage: new TokenUsage(120, 45, 0.0150m))));
        h.Registry.Register(new ScriptedExecutor(NodeType.Cleanup,
            new NodeOutcome.NodeStarting("cleanup"),
            new NodeOutcome.Terminal("done")));

        h.SeedRun("s");
        await h.RunAsync();

        var aiNode = h.ReloadRunNodes().Single(rn => rn.LoopNodeId == h.NodesById["a"].Id);
        Assert.Equal(120, aiNode.InputTokens);
        Assert.Equal(45, aiNode.OutputTokens);
        Assert.Equal(0.0150m, aiNode.CostUsd);
    }

    [Fact]
    public async Task Persists_turns_model_cache_split_and_check_shim_bypasses_even_when_no_tokens_or_cost_were_reported()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("s", NodeType.Start);
        h.AddNode("a", NodeType.AI);
        h.AddNode("c", NodeType.Cleanup);
        h.AddEdge("s", "a", EdgeType.OnSuccess);
        h.AddEdge("a", "c", EdgeType.OnSuccess);

        h.Registry.Register(new ScriptedExecutor(NodeType.Start,
            new NodeOutcome.NodeStarting("start"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "worktree=/tmp/x")));
        h.Registry.Register(new ScriptedExecutor(NodeType.AI,
            new NodeOutcome.NodeStarting("ai"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "ai output",
                Usage: new TokenUsage(0, 0, null, "Claude", CacheReadTokens: 0, CacheWriteTokens: 0, Turns: 3, Model: "claude-haiku-5-5", CheckShimBypasses: 2))));
        h.Registry.Register(new ScriptedExecutor(NodeType.Cleanup,
            new NodeOutcome.NodeStarting("cleanup"),
            new NodeOutcome.Terminal("done")));

        h.SeedRun("s");
        await h.RunAsync();

        var aiNode = h.ReloadRunNodes().Single(rn => rn.LoopNodeId == h.NodesById["a"].Id);
        Assert.Equal(3, aiNode.Turns);
        Assert.Equal("claude-haiku-5-5", aiNode.Model);
        Assert.Equal(2, aiNode.CheckShimBypasses);
        Assert.Null(aiNode.InputTokens);
    }

    [Fact]
    public async Task Persists_copilot_provider_run_stamping_provider_with_null_tokens()
    {
        // A Copilot (subscription-auth CLI) run reports no tokens/cost, so the
        // executor stamps only the provider name onto a zero-usage TokenUsage.
        // The node result must still persist: the provider is recorded for the
        // analytics dashboard while the token/cost columns stay null.
        using var h = new LoopEngineHarness();
        h.AddNode("s", NodeType.Start);
        h.AddNode("a", NodeType.AI);
        h.AddNode("c", NodeType.Cleanup);
        h.AddEdge("s", "a", EdgeType.OnSuccess);
        h.AddEdge("a", "c", EdgeType.OnSuccess);

        h.Registry.Register(new ScriptedExecutor(NodeType.Start,
            new NodeOutcome.NodeStarting("start"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "worktree=/tmp/x")));
        h.Registry.Register(new ScriptedExecutor(NodeType.AI,
            new NodeOutcome.NodeStarting("ai"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "ai output",
                Usage: new TokenUsage(0, 0, null, "Copilot"))));
        h.Registry.Register(new ScriptedExecutor(NodeType.Cleanup,
            new NodeOutcome.NodeStarting("cleanup"),
            new NodeOutcome.Terminal("done")));

        h.SeedRun("s");
        await h.RunAsync();

        var aiNode = h.ReloadRunNodes().Single(rn => rn.LoopNodeId == h.NodesById["a"].Id);
        Assert.Equal("Copilot", aiNode.AiProvider);
        Assert.Null(aiNode.InputTokens);
        Assert.Null(aiNode.OutputTokens);
        Assert.Null(aiNode.CostUsd);
    }

    [Fact]
    public async Task Persists_what_a_failed_node_used()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("s", NodeType.Start);
        h.AddNode("a", NodeType.AI);
        h.AddNode("c", NodeType.Cleanup);
        h.AddEdge("s", "a", EdgeType.OnSuccess);
        h.AddEdge("a", "c", EdgeType.OnFailure);

        h.Registry.Register(new ScriptedExecutor(NodeType.Start,
            new NodeOutcome.NodeStarting("start"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "worktree=/tmp/x")));
        h.Registry.Register(new ScriptedExecutor(NodeType.AI,
            new NodeOutcome.NodeStarting("ai"),
            new NodeOutcome.Fail(EdgeType.OnFailure, "boom",
                Usage: new TokenUsage(120, 45, 0.0150m, "Claude", Model: "claude-haiku-5-5"))));
        h.Registry.Register(new ScriptedExecutor(NodeType.Cleanup,
            new NodeOutcome.NodeStarting("cleanup"),
            new NodeOutcome.Terminal("done")));

        h.SeedRun("s");
        await h.RunAsync();

        var aiNode = h.ReloadRunNodes().Single(rn => rn.LoopNodeId == h.NodesById["a"].Id);
        Assert.Equal((LoopRunNodeStatus.Failed, "boom"), (aiNode.Status, aiNode.Error));
        Assert.Equal((120L, 45L, 0.0150m), (aiNode.InputTokens, aiNode.OutputTokens, aiNode.CostUsd));
        Assert.Equal(("Claude", "claude-haiku-5-5"), (aiNode.AiProvider, aiNode.Model));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Persists_what_an_interrupted_node_used(bool paused)
    {
        var usage = new TokenUsage(120, 45, 0.0150m, "Claude", Model: "claude-haiku-5-5");
        using var h = new LoopEngineHarness();
        h.AddNode("a", NodeType.AI);
        var pausedNode = new FailsAfterPauseExecutor(usage);
        h.Registry.Register(paused
            ? pausedNode
            : new ScriptedExecutor(NodeType.AI,
                new NodeOutcome.NodeStarting("ai"),
                new NodeOutcome.Interrupted("throttled", Usage: usage)));
        h.SeedRun("a");

        if (paused)
        {
            await h.LaunchAsync();
            await pausedNode.Entered.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
            await h.Engine.HaltRunAsync(h.RunId);
            pausedNode.Release();
            await h.WaitUntilIdleAsync();
        }
        else
        {
            await h.RunAsync();
        }

        var aiNode = Assert.Single(h.ReloadRunNodes());
        Assert.Equal((LoopRunNodeStatus.Interrupted, paused ? "Run cancelled" : "throttled"), (aiNode.Status, aiNode.Error));
        Assert.Equal((120L, 45L, 0.0150m), (aiNode.InputTokens, aiNode.OutputTokens, aiNode.CostUsd));
        Assert.Equal(("Claude", "claude-haiku-5-5"), (aiNode.AiProvider, aiNode.Model));
    }

    /// <summary>
    /// As the AI node does when its agent is killed: a failure with what it used. Held back until the pause has returned,
    /// as both write through the harness's one database context.
    /// </summary>
    private sealed class FailsAfterPauseExecutor(TokenUsage usage) : INodeExecutor
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public NodeType NodeType => NodeType.AI;

        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public void Release() => _released.TrySetResult();

        public async IAsyncEnumerable<NodeOutcome> ExecuteAsync(NodeExecutionContext ctx)
        {
            yield return new NodeOutcome.NodeStarting("ai");
            _entered.TrySetResult();
            await _released.Task;
            yield return new NodeOutcome.Fail(EdgeType.OnFailure, "timed out", Usage: usage);
        }
    }

    [Fact]
    public async Task Leaves_token_columns_null_when_a_node_reports_no_usage()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("s", NodeType.Start);
        h.AddNode("a", NodeType.Cmd);
        h.AddNode("c", NodeType.Cleanup);
        h.AddEdge("s", "a", EdgeType.OnSuccess);
        h.AddEdge("a", "c", EdgeType.OnSuccess);

        h.Registry.Register(new ScriptedExecutor(NodeType.Start,
            new NodeOutcome.NodeStarting("start"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "worktree=/tmp/x")));
        h.Registry.Register(new ScriptedExecutor(NodeType.Cmd,
            new NodeOutcome.NodeStarting("cmd"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "cmd output")));
        h.Registry.Register(new ScriptedExecutor(NodeType.Cleanup,
            new NodeOutcome.NodeStarting("cleanup"),
            new NodeOutcome.Terminal("done")));

        h.SeedRun("s");
        await h.RunAsync();

        var cmdNode = h.ReloadRunNodes().Single(rn => rn.LoopNodeId == h.NodesById["a"].Id);
        Assert.Null(cmdNode.InputTokens);
        Assert.Null(cmdNode.OutputTokens);
        Assert.Null(cmdNode.CostUsd);
    }
}
