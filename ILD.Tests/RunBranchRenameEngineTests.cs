using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Data.Entities;
using ILD.Data.Enums;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests;

/// <summary>
/// When the engine applies a branch rename a person asked for: before the next node runs and never while one does,
/// and at once for a run that is parked with nobody driving it.
/// </summary>
public class RunBranchRenameEngineTests
{
    private const string Old = "ild/wi-1-run-old";
    private const string New = "feature/new";

    /// <summary>A node that records the branch the run had when it started, and can ask for a rename while it runs.</summary>
    private sealed class BranchWatcher(Func<Task>? whileRunning = null) : INodeExecutor
    {
        public NodeType NodeType => NodeType.AI;
        public List<string?> Branches { get; } = [];

        public async IAsyncEnumerable<NodeOutcome> ExecuteAsync(NodeExecutionContext ctx)
        {
            Branches.Add(ctx.Run.BranchName);
            if (whileRunning is not null) await whileRunning();
            yield return new NodeOutcome.Success(EdgeType.OnSuccess, "ok");
        }
    }

    private static (LoopEngineHarness H, Mock<IRunBranchRenameService> Service) Harness()
    {
        var service = new Mock<IRunBranchRenameService>();
        var h = new LoopEngineHarness(configure: s => s.AddSingleton(service.Object));
        // What the real service does to the row once it applies a rename.
        service.Setup(s => s.ApplyPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid id, CancellationToken _) =>
            {
                var run = (await h.Db.LoopRuns.GetByIdAsync(id))!;
                await h.Db.LoopRuns.RecordBranchRenameAsync(id, run.PendingBranchName, "renamed");
            });
        return (h, service);
    }

    private static LoopRun Seed(LoopEngineHarness h, LoopRunStatus status = LoopRunStatus.Running, string? pending = null)
    {
        var run = h.SeedRun("a", status);
        run.BranchName = Old;
        run.WorktreePath = "/wt/x";
        h.Db.Context.SaveChanges();
        if (pending is not null) h.Db.LoopRuns.SetPendingBranchNameAsync(run.Id, pending).GetAwaiter().GetResult();
        return run;
    }

    [Fact]
    public async Task A_rename_asked_for_while_a_node_runs_is_applied_before_the_next_node_not_during_this_one()
    {
        var (h, service) = Harness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        h.AddNode("b", NodeType.AI);
        h.AddEdge("a", "b", EdgeType.OnSuccess);
        var asked = false;
        var watcher = new BranchWatcher(async () =>
        {
            if (asked) return;
            asked = true;
            await h.Db.LoopRuns.SetPendingBranchNameAsync(h.RunId, New);
        });
        h.Registry.Register(watcher);
        Seed(h);

        await h.RunAsync();

        Assert.Equal([Old, New], watcher.Branches);
        service.Verify(s => s.ApplyPendingAsync(h.RunId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(New, h.ReloadRun().BranchName);
    }

    [Fact]
    public async Task A_rename_asked_for_before_the_run_is_driven_is_applied_before_its_first_node()
    {
        var (h, _) = Harness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        var watcher = new BranchWatcher();
        h.Registry.Register(watcher);
        Seed(h, pending: New);

        await h.RunAsync();

        Assert.Equal([New], watcher.Branches);
    }

    [Fact]
    public async Task A_rename_asked_for_while_an_agent_terminal_is_open_is_applied_when_it_closes()
    {
        var holds = new AgentTerminalHolds();
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Mock<IRunBranchRenameService>();
        service.Setup(s => s.ApplyPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => applied.TrySetResult())
            .Returns(Task.CompletedTask);
        using var h = new LoopEngineHarness(configure: s => s.AddSingleton(service.Object).AddSingleton(holds));
        h.AddNode("a", NodeType.AI);
        Seed(h, LoopRunStatus.WaitingHuman, New);
        var terminal = holds.TryOpen(h.RunId)!;

        Assert.False(await h.Engine.ApplyPendingBranchRenameAsync(h.RunId));
        Assert.False(applied.Task.IsCompleted);
        terminal.Dispose();

        await applied.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        await h.WaitUntilIdleAsync();
    }

    /// <summary>A node that asks for a rename while it runs, then ends as scripted.</summary>
    private sealed class AsksThen(LoopEngineHarness h, NodeOutcome last, NodeType type = NodeType.AI, bool cancelRun = false) : INodeExecutor
    {
        public NodeType NodeType => type;

        public async IAsyncEnumerable<NodeOutcome> ExecuteAsync(NodeExecutionContext ctx)
        {
            await h.Db.LoopRuns.SetPendingBranchNameAsync(h.RunId, New);
            if (cancelRun)
            {
                await h.Db.LoopRuns.MarkEndedAsync(h.RunId, LoopRunStatus.Cancelled, DateTime.UtcNow, null);
                throw new OperationCanceledException();
            }
            yield return last;
        }
    }

    [Fact]
    public async Task A_rename_asked_for_during_the_node_that_parks_the_run_is_applied_when_the_drive_stops()
    {
        var (h, service) = Harness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        h.Registry.Register(new AsksThen(h, new NodeOutcome.Fail(EdgeType.OnFailure, "boom")));
        Seed(h);

        await h.RunAsync();

        Assert.Equal(LoopRunStatus.WaitingHuman, h.ReloadRun().Status);
        service.Verify(s => s.ApplyPendingAsync(h.RunId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(New, h.ReloadRun().BranchName);
    }

    [Fact]
    public async Task A_rename_asked_for_during_the_terminal_node_is_settled_once_with_the_run_completed()
    {
        var (h, service) = Harness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        h.AddNode("c", NodeType.Cleanup);
        h.AddEdge("a", "c", EdgeType.OnSuccess);
        h.Registry.Register(new ScriptedExecutor(NodeType.AI, new NodeOutcome.NodeStarting("work"), new NodeOutcome.Success(EdgeType.OnSuccess, "ok")));
        h.Registry.Register(new AsksThen(h, new NodeOutcome.Terminal("done"), NodeType.Cleanup));
        Seed(h);
        var statuses = new List<LoopRunStatus>();
        service.Setup(s => s.ApplyPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid id, CancellationToken _) => statuses.Add((await h.Db.LoopRuns.GetByIdAsync(id))!.Status));

        await h.RunAsync();

        Assert.Equal([LoopRunStatus.Completed], statuses);
    }

    [Fact]
    public async Task A_run_cancelled_during_the_node_that_asked_for_a_rename_has_the_request_settled()
    {
        var (h, service) = Harness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        h.Registry.Register(new AsksThen(h, new NodeOutcome.Success(EdgeType.OnSuccess, "ok"), cancelRun: true));
        Seed(h);
        var statuses = new List<LoopRunStatus>();
        service.Setup(s => s.ApplyPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid id, CancellationToken ct) =>
            {
                Assert.False(ct.IsCancellationRequested);
                statuses.Add((await h.Db.LoopRuns.GetByIdAsync(id))!.Status);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.RunAsync());

        Assert.Equal([LoopRunStatus.Cancelled], statuses);
    }


    [Fact]
    public async Task A_run_with_nothing_pending_never_calls_the_service()
    {
        var (h, service) = Harness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        h.Registry.Register(new BranchWatcher());
        Seed(h);

        await h.RunAsync();

        service.Verify(s => s.ApplyPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_parked_run_is_renamed_at_once()
    {
        var (h, service) = Harness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        Seed(h, LoopRunStatus.WaitingHuman, pending: New);

        var applied = await h.Engine.ApplyPendingBranchRenameAsync(h.RunId);

        Assert.True(applied);
        service.Verify(s => s.ApplyPendingAsync(h.RunId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(New, h.ReloadRun().BranchName);
        Assert.DoesNotContain(h.RunId, await h.Engine.GetActiveRunIdsAsync());
    }

    [Fact]
    public async Task A_parked_run_cancelled_while_its_rename_runs_has_its_worktree_removed_once_the_rename_lets_it_go()
    {
        var service = new Mock<IRunBranchRenameService>();
        var cleaner = new Mock<IFinishedRunCleaner>();
        var h = new LoopEngineHarness(configure: s => s.AddSingleton(service.Object).AddSingleton(cleaner.Object));
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        Seed(h, LoopRunStatus.WaitingHuman, pending: New);
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        service.Setup(s => s.ApplyPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, CancellationToken _) => { entered.SetResult(); await release.Task; });
        // Whether the engine still owned the run each time it asked for the worktree to go: the cleaner skips a run that is owned.
        var ownedAtCleanup = new List<bool>();
        cleaner.Setup(c => c.RemoveLocalStateAsync(h.RunId, It.IsAny<bool>()))
            .Returns(async (Guid id, bool _) => { ownedAtCleanup.Add((await h.Engine.GetActiveRunIdsAsync()).Contains(id)); return true; });

        var applying = h.Engine.ApplyPendingBranchRenameAsync(h.RunId);
        await entered.Task.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        await h.Engine.StopRunAsync(h.RunId, "cancelled");
        release.SetResult();
        await applying;

        Assert.Contains(false, ownedAtCleanup);
    }

    [Fact]
    public async Task A_pending_rename_with_no_service_to_apply_it_stops_the_drive_instead_of_running_on_under_the_old_name()
    {
        var h = new LoopEngineHarness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        var watcher = new BranchWatcher();
        h.Registry.Register(watcher);
        Seed(h, pending: New);

        await h.LaunchAsync();
        await h.WaitUntilIdleAsync();

        Assert.Empty(watcher.Branches);
        Assert.NotEqual(LoopRunStatus.Running, h.ReloadRun().Status);
    }

    [Fact]
    public async Task A_running_run_is_left_pending_for_its_driver()
    {
        var (h, service) = Harness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        Seed(h, pending: New);

        var applied = await h.Engine.ApplyPendingBranchRenameAsync(h.RunId);

        Assert.False(applied);
        service.Verify(s => s.ApplyPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(Old, h.ReloadRun().BranchName);
    }

    [Fact]
    public async Task A_run_a_driver_owns_is_left_pending()
    {
        var (h, service) = Harness();
        using var _ = h;
        h.AddNode("a", NodeType.AI);
        var blocker = new BlockingExecutor(NodeType.AI);
        h.Registry.Register(blocker);
        Seed(h);
        await h.LaunchAsync();
        await blocker.Entered.WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        await h.Db.LoopRuns.SetPendingBranchNameAsync(h.RunId, New);

        var applied = await h.Engine.ApplyPendingBranchRenameAsync(h.RunId);

        Assert.False(applied);
        service.Verify(s => s.ApplyPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        await h.Engine.PauseRunAsync(h.RunId);
        await h.WaitUntilIdleAsync();
    }
}
