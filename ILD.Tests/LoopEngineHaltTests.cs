using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Moq;

namespace ILD.Tests;

/// <summary>
/// State-machine coverage for the halt-and-steer control plane:
/// <see cref="ILD.Core.Services.Interfaces.ILoopEngine.HaltRunAsync"/> and
/// <see cref="ILD.Core.Services.Interfaces.ILoopEngine.ResumeFromHaltAsync"/>.
/// </summary>
public class LoopEngineHaltTests
{
    [Fact]
    public async Task Halt_running_ai_node_parks_run_waiting_human_and_keeps_current_node()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("ai", NodeType.AI);
        var seeded = h.SeedRun("ai");

        await h.Engine.HaltRunAsync(h.RunId);

        var run = h.ReloadRun();
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
        Assert.True(run.IsHalted);
        // CurrentNodeId is kept so the resume can re-run the same AI node.
        Assert.Equal(seeded.CurrentNodeId, run.CurrentNodeId);
    }

    [Fact]
    public async Task Halt_is_noop_when_current_node_is_not_ai()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("cmd", NodeType.Cmd);
        h.SeedRun("cmd");

        await h.Engine.HaltRunAsync(h.RunId);

        var run = h.ReloadRun();
        Assert.Equal(LoopRunStatus.Running, run.Status);
        Assert.False(run.IsHalted);
    }

    [Fact]
    public async Task Halt_is_noop_when_run_is_not_running()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("ai", NodeType.AI);
        h.SeedRun("ai", LoopRunStatus.WaitingHuman);

        await h.Engine.HaltRunAsync(h.RunId);

        var run = h.ReloadRun();
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
        Assert.False(run.IsHalted);
    }

    [Fact]
    public async Task ResumeFromHalt_sets_steering_note_clears_halt_and_runs()
    {
        using var h = new LoopEngineHarness();
        // A no-op AI executor lets the resume's background loop re-enter the
        // node and stop cleanly instead of crashing on a missing executor.
        h.Registry.Register(new ScriptedExecutor(NodeType.AI));
        h.AddNode("ai", NodeType.AI);
        h.SeedRun("ai");
        await h.Engine.HaltRunAsync(h.RunId);

        await h.Engine.ResumeFromHaltAsync(h.RunId, "tighten the tests");
        await h.WaitUntilIdleAsync();

        var run = h.ReloadRun();
        Assert.Equal("tighten the tests", run.SteeringNote);
        Assert.False(run.IsHalted);
        Assert.Equal(LoopRunStatus.Running, run.Status);
    }

    [Fact]
    public async Task ResumeFromHalt_drives_the_run_when_its_work_item_cannot_be_moved()
    {
        using var h = new LoopEngineHarness();
        var ai = new ScriptedExecutor(NodeType.AI);
        h.Registry.Register(ai);
        h.AddNode("ai", NodeType.AI);
        h.SeedRun("ai");
        await h.Engine.HaltRunAsync(h.RunId);
        h.WorkItemsMock.Setup(m => m.TransitionAsync(
                It.IsAny<WorkItemActor>(), h.WorkItemId, RemoteWorkItemStatus.Running,
                It.IsAny<string?>(), It.IsAny<string?>(), h.RunId, It.IsAny<string?>()))
            .ThrowsAsync(new HttpRequestException("unreachable"));

        await h.Engine.ResumeFromHaltAsync(h.RunId, null);
        await h.WaitUntilIdleAsync();

        Assert.Equal(1, ai.Invocations);
    }

    [Fact]
    public async Task RetryFromNode_clears_halt_state_so_steer_dialog_does_not_stick()
    {
        using var h = new LoopEngineHarness();
        h.Registry.Register(new ScriptedExecutor(NodeType.AI));
        h.AddNode("ai", NodeType.AI);
        h.SeedRun("ai");
        await h.Engine.HaltRunAsync(h.RunId);

        // Restart the run a different way than ResumeFromHalt: retry an earlier
        // node. This is the path that left IsHalted stuck on, keeping the steer
        // dialog visible the next time the run parked for human feedback.
        var retryNode = SeedRunNode(h, "ai");
        await h.Engine.RetryFromNodeAsync(h.RunId, retryNode.Id);
        await h.WaitUntilIdleAsync();

        var run = h.ReloadRun();
        Assert.False(run.IsHalted);
        Assert.Null(run.HumanFeedbackReason);
        Assert.Null(run.SteeringNote);
    }

    // Seeds a LoopRunNode for the run so RetryFromNodeAsync has a target visit
    // to walk back from.
    private static LoopRunNode SeedRunNode(LoopEngineHarness h, string nodeKey)
    {
        var runNode = new LoopRunNode
        {
            Id = Guid.NewGuid(),
            LoopRunId = h.RunId,
            LoopNodeId = h.NodesById[nodeKey].Id,
            Status = LoopRunNodeStatus.Interrupted,
        };
        h.Db.Context.LoopRunNodes.Add(runNode);
        h.Db.Context.SaveChanges();
        return runNode;
    }

    [Fact]
    public async Task ResumeFromHalt_is_noop_when_run_is_not_halted()
    {
        using var h = new LoopEngineHarness();
        h.AddNode("ai", NodeType.AI);
        // Parked at a Human/PR node (WaitingHuman) but NOT halted — must be
        // refused so a steer can't hijack a genuine human-feedback park.
        h.SeedRun("ai", LoopRunStatus.WaitingHuman);

        await h.Engine.ResumeFromHaltAsync(h.RunId, "should be ignored");

        var run = h.ReloadRun();
        Assert.Equal(LoopRunStatus.WaitingHuman, run.Status);
        Assert.Null(run.SteeringNote);
    }
}
