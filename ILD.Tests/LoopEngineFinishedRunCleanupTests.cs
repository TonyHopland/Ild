using ILD.Core.Services.Implementations;
using ILD.Core.Services.Interfaces;
using ILD.Core.Services.Remote;
using ILD.Data;
using ILD.Data.Entities;
using ILD.Data.Enums;
using ILD.Data.Stores;
using ILD.Data.Stores.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace ILD.Tests;

/// <summary>
/// A run that ends loses its worktree, local branch and session snapshots, but only once
/// no loop drives it any more; its row, event log included, stays.
/// </summary>
public class LoopEngineFinishedRunCleanupTests
{
    [Fact]
    public async Task A_run_that_completes_at_its_Cleanup_node_loses_its_local_state_after_the_loop_exits_and_keeps_its_history()
    {
        var reclaimer = ReclaimerRemovingNothing();
        using var h = NewHarness(reclaimer, out var cleaner);
        h.AddNode("c", NodeType.Cleanup);
        h.Registry.Register(new ScriptedExecutor(NodeType.Cleanup,
            new NodeOutcome.NodeStarting("c"),
            new NodeOutcome.Terminal("cleaned")));
        var run = h.SeedRun("c");
        await GiveLocalStateAsync(h, run);
        bool? ownedWhileRemoving = null;
        reclaimer.Setup(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>())).Returns(async (LoopRun r) =>
        {
            ownedWhileRemoving = (await h.Engine.GetActiveRunIdsAsync()).Contains(r.Id);
            return true;
        });

        await h.LaunchAsync();
        await cleaner.Removed(run.Id).WaitAsync(TestLimits.Wait, TestContext.Current.CancellationToken);
        await h.WaitUntilIdleAsync();

        var after = h.ReloadRun();
        Assert.Equal(LoopRunStatus.Completed, after.Status);
        Assert.Null(after.WorktreePath);
        Assert.Null(after.BranchName);
        Assert.Equal(0, FinishedRunCleanerWiring.SnapshotCount(h.Db, run.Id));
        Assert.Contains(h.ReloadEvents(), e => e.EventType == EventType.LoopRunCompleted);
        Assert.NotEmpty(h.ReloadRunNodes());
        Assert.False(ownedWhileRemoving);
        reclaimer.Verify(r => r.ReclaimLocalStateAsync(It.Is<LoopRun>(x => x.Id == run.Id)), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_a_parked_run_removes_its_local_state_inline(bool viaCancelButton)
    {
        var reclaimer = ReclaimerRemovingNothing();
        using var h = NewHarness(reclaimer, out _);
        h.AddNode("a", NodeType.AI);
        var run = h.SeedRun("a", LoopRunStatus.WaitingHuman);
        await GiveLocalStateAsync(h, run);

        if (viaCancelButton)
            await h.Engine.CancelRunAsync(run.Id);
        else
            await h.Engine.StopRunAsync(run.Id, "PR closed");

        var after = h.ReloadRun();
        Assert.Equal(LoopRunStatus.Cancelled, after.Status);
        Assert.Null(after.WorktreePath);
        Assert.Null(after.BranchName);
        Assert.Equal(0, FinishedRunCleanerWiring.SnapshotCount(h.Db, run.Id));
        Assert.Contains(h.ReloadEvents(), e => e.EventType == EventType.LoopRunCancelled);
    }

    /// <summary>The answer may be wrong: a server on an empty or restored database knows none of the items this ILD works on.</summary>
    [Theory]
    [InlineData(RemoteClaimStates.Gone)]
    [InlineData(RemoteClaimStates.Moved)]
    public async Task A_run_that_lost_its_item_keeps_its_work_and_says_where_it_is(string state)
    {
        var opts = new WorkItemServerOptions { BaseUrl = "http://server.test", ApiKey = "key" };
        var client = new Mock<IWorkItemServerClient>();
        client.Setup(c => c.HeartbeatAsync(opts, It.IsAny<IReadOnlyList<RemoteHeldItem>>(), It.IsAny<WorkItemActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkItemServerOptions _, IReadOnlyList<RemoteHeldItem> held, WorkItemActor _, CancellationToken _) =>
                new RemoteHeartbeatResponse { Items = [.. held.Select(i => new RemoteHeldItemState(i.Id, state))] });
        var reclaimer = ReclaimerRemovingNothing();
        using var h = NewHarness(reclaimer, out _, client.Object);
        h.AddNode("a", NodeType.AI);
        var run = h.SeedRun("a", LoopRunStatus.WaitingHuman);
        await GiveLocalStateAsync(h, run);

        await new WorkItemClaims(h.Services.GetRequiredService<IServiceScopeFactory>(), TestActors.Instance)
            .SettleAllAsync(opts, TestContext.Current.CancellationToken);

        reclaimer.Verify(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>()), Times.Never);
        var after = h.ReloadRun();
        Assert.Equal((LoopRunStatus.Cancelled, true), (after.Status, after.WorkKept));
        Assert.Contains("/tmp/wt/engine-run", after.HumanFeedbackReason);
        Assert.Contains(h.ReloadEvents(), e => e.EventType == EventType.LoopRunCancelled && e.Data == after.HumanFeedbackReason);
        Assert.Equal(1, FinishedRunCleanerWiring.SnapshotCount(h.Db, run.Id));
    }

    [Fact]
    public async Task A_run_parked_at_a_dead_end_keeps_its_local_state_until_it_is_cancelled()
    {
        var reclaimer = ReclaimerRemovingNothing();
        using var h = NewHarness(reclaimer, out _);
        h.AddNode("pr", NodeType.AI, "Pull Request");
        h.Registry.Register(new ScriptedExecutor(NodeType.AI,
            new NodeOutcome.NodeStarting("work"),
            new NodeOutcome.Success(EdgeType.OnSuccess, "done")));
        var run = h.SeedRun("pr");
        await GiveLocalStateAsync(h, run);

        await h.LaunchAsync();
        await h.WaitUntilIdleAsync();

        var parked = h.ReloadRun();
        Assert.Equal(LoopRunStatus.WaitingHuman, parked.Status);
        Assert.Equal(HumanFeedbackReasons.DeadEnd, parked.HumanFeedbackReason);
        Assert.Equal("/tmp/wt/engine-run", parked.WorktreePath);
        Assert.Equal("ild/wi-x-run-engine", parked.BranchName);
        Assert.Equal(1, FinishedRunCleanerWiring.SnapshotCount(h.Db, run.Id));
        reclaimer.Verify(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>()), Times.Never);

        await h.Engine.CancelRunAsync(run.Id);

        var after = h.ReloadRun();
        Assert.Equal(LoopRunStatus.Cancelled, after.Status);
        Assert.Null(after.WorktreePath);
        Assert.Null(after.BranchName);
        reclaimer.Verify(r => r.ReclaimLocalStateAsync(It.Is<LoopRun>(x => x.Id == run.Id)), Times.Once);
    }

    [Fact]
    public async Task A_run_whose_removal_fails_still_completes_and_its_item_still_goes_to_Done()
    {
        var reclaimer = new Mock<IRunReclaimer>();
        reclaimer.Setup(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>())).ThrowsAsync(new IOException("Directory not empty"));
        using var h = NewHarness(reclaimer, out _);
        h.AddNode("a", NodeType.AI);
        var run = h.SeedRun("a", LoopRunStatus.WaitingHuman);
        await GiveLocalStateAsync(h, run);

        await h.Engine.CancelRunAsync(run.Id);

        var after = h.ReloadRun();
        Assert.Equal(LoopRunStatus.Cancelled, after.Status);
        Assert.Equal("/tmp/wt/engine-run", after.WorktreePath);
        h.WorkItemsMock.Verify(m => m.TransitionAsync(
            It.IsAny<ILD.Core.Services.Remote.WorkItemActor>(), h.WorkItemId, ILD.Core.Services.Remote.RemoteWorkItemStatus.HumanFeedback,
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<string?>()), Times.Once);
    }

    private static Mock<IRunReclaimer> ReclaimerRemovingNothing()
    {
        var m = new Mock<IRunReclaimer>();
        m.Setup(r => r.ReclaimLocalStateAsync(It.IsAny<LoopRun>())).ReturnsAsync(true);
        return m;
    }

    private static LoopEngineHarness NewHarness(Mock<IRunReclaimer> reclaimer, out SignallingCleaner cleaner, IWorkItemServerClient? server = null)
    {
        var signalling = new SignallingCleaner();
        cleaner = signalling;
        return new LoopEngineHarness(configure: services =>
        {
            services.AddSingleton(reclaimer.Object);
            if (server is not null) services.AddSingleton(server);
            services.AddSingleton<IAdapterSessionSnapshotStore>(sp => new AdapterSessionSnapshotStore(sp.GetRequiredService<AppDbContext>()));
            services.AddRealFinishedRunCleaner();
            var real = services.Last(d => d.ServiceType == typeof(IFinishedRunCleaner));
            services.Remove(real);
            services.AddSingleton<IFinishedRunCleaner>(sp =>
            {
                signalling.Inner = (IFinishedRunCleaner)real.ImplementationFactory!(sp);
                return signalling;
            });
        });
    }

    private static async Task GiveLocalStateAsync(LoopEngineHarness h, LoopRun run)
    {
        run.WorktreePath = "/tmp/wt/engine-run";
        run.BranchName = "ild/wi-x-run-engine";
        await h.Db.Context.SaveChangesAsync(TestContext.Current.CancellationToken);
        await FinishedRunCleanerWiring.SeedSnapshotAsync(h.Db, run.Id);
    }

    /// <summary>The real cleaner, reporting when it has removed a run's state.</summary>
    internal sealed class SignallingCleaner : IFinishedRunCleaner
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, TaskCompletionSource> _removed = new();

        public IFinishedRunCleaner Inner { get; set; } = null!;

        public Task Removed(Guid runId) => Signal(runId).Task;

        public async Task<bool> RemoveLocalStateAsync(Guid runId, bool includeKept = false)
        {
            var removed = await Inner.RemoveLocalStateAsync(runId, includeKept);
            if (removed) Signal(runId).TrySetResult();
            return removed;
        }

        private TaskCompletionSource Signal(Guid runId)
            => _removed.GetOrAdd(runId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
